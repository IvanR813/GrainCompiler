using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;
using SqlParser;

const int MaxRows = 50;
const string Usage = """
    Upotreba:
      (bez argumenata)            ugradjeni primer
      "SELECT ..." | upit.sql     upit nad ugradjenom semom
      baza.db  upit.sql           upit nad postojecom SQLite bazom (samo citanje)
      sema.sql upit.sql           skripta sa CREATE/INSERT se izvrsi u memoriji, pa upit nad njom
    """;
const string DemoSchema = """
    CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
    CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
    CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
    INSERT INTO customer VALUES (1, 'Ana');
    INSERT INTO orders   VALUES (1, 1, 100), (2, 1, 200);
    INSERT INTO payments VALUES (7, 1, 10), (8, 1, 20), (9, 1, 30);
    """;
const string DemoQuery = """
    SELECT c.id, SUM(o.amount), SUM(p.amount)
    FROM customer c
    JOIN orders o ON o.customer_id = c.id
    JOIN payments p ON p.customer_id = c.id
    GROUP BY c.id
    """;

if (args.Length > 2)
{
    Console.Error.WriteLine(Usage);
    return 2;
}

try
{
    using var connection = args.Length == 2 ? OpenSource(args[0]) : OpenScript(DemoSchema);
    Run(connection, args.Length == 0 ? DemoQuery : ReadSql(args[^1]));
    return 0;
}
catch (Exception e) when (e is NotSupportedException or InvalidOperationException
                              or ParserException or SqliteException or IOException)
{
    Console.Error.WriteLine($"\nGRESKA: {e.Message}");
    return 1;
}

// Sve sto se zavrsava na .sql je putanja, ostalo je sam tekst upita.
static string ReadSql(string arg) =>
    arg.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? File.ReadAllText(arg) : arg;

static SqliteConnection OpenSource(string path)
{
    // Bez ove provere bi SQLite za pogresnu putanju mogao da napravi novu, praznu bazu.
    if (!File.Exists(path))
        throw new FileNotFoundException($"Ne postoji fajl '{Path.GetFullPath(path)}'.");
    if (path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        return OpenScript(File.ReadAllText(path));

    var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadOnly
    }.ToString());
    connection.Open();
    return connection;
}

static SqliteConnection OpenScript(string script)
{
    var connection = new SqliteConnection("Data Source=:memory:");
    connection.Open();
    using var setup = connection.CreateCommand();
    setup.CommandText = script;
    setup.ExecuteNonQuery();
    return connection;
}

static void Run(SqliteConnection connection, string sql)
{
    Console.WriteLine("=== 1. SEMA ===");
    var catalog = SchemaCatalog.FromSqlite(connection);
    foreach (var table in catalog.Tables.Values)
        Console.WriteLine($"{table.Name}({string.Join(", ", table.Columns.Select(c => c.Name))})  kljucevi: " +
            string.Join("; ", table.Keys.Select(k => "{" + string.Join(", ", k.Columns) + "}")));

    Console.WriteLine("\n=== 2. PARSER ===");
    var ast = new SqlFrontend().Parse(sql);
    Console.WriteLine($"{ast.GetType().Name}: {ast.ToSql()}");
    QueryValidator.EnsureValid(connection, sql);

    Console.WriteLine("\n=== 3. PLAN ===");
    var plan = new RelNodeBuilder().Build(ast);
    PrintPlan(plan, 0);

    Console.WriteLine("\n=== 4. PRESUDA ===");
    foreach (var verdict in new HazardDetector().Detect(plan, catalog))
    {
        Console.WriteLine($"{verdict.Aggregate.Kind}({Show(verdict.Aggregate.Argument)}): {verdict.Kind}");
        foreach (var step in verdict.Steps)
            Console.WriteLine($"   {step.Alias} je odredjen preko kljuca {{{string.Join(", ", step.Key.Columns)}}}");
        Console.WriteLine($"   {verdict.Explanation}");
    }

    Console.WriteLine("\n=== 5. STA VRACA BAZA ===");
    using var query = connection.CreateCommand();
    query.CommandText = sql;
    using var reader = query.ExecuteReader();
    var count = 0;
    while (reader.Read())
    {
        if (count++ == MaxRows)
        {
            Console.WriteLine($"... (prikazano prvih {MaxRows} redova)");
            break;
        }
        Console.WriteLine(string.Join(" | ", Enumerable.Range(0, reader.FieldCount)
            .Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i))));
    }
}

static void PrintPlan(RelNode node, int depth)
{
    var pad = new string(' ', depth * 3);
    switch (node)
    {
        case ProjectNode p:
            Console.WriteLine($"{pad}Project [{string.Join(", ", p.Columns.Select(Show))}]");
            PrintPlan(p.Input, depth + 1);
            break;
        case AggregateNode a:
            Console.WriteLine($"{pad}Aggregate grupa=[{string.Join(", ", a.GroupKeys.Select(Show))}] " +
                              $"agregati=[{string.Join(", ", a.Aggregates.Select(x => $"{x.Kind}({Show(x.Argument)})"))}]");
            PrintPlan(a.Input, depth + 1);
            break;
        case FilterNode f:
            Console.WriteLine($"{pad}Filter {Show(f.Predicate)}");
            PrintPlan(f.Input, depth + 1);
            break;
        case JoinNode j:
            Console.WriteLine($"{pad}Join {Show(j.On)}");
            PrintPlan(j.Left, depth + 1);
            PrintPlan(j.Right, depth + 1);
            break;
        case ScanNode s:
            Console.WriteLine($"{pad}Scan {s.TableName} {s.Alias}");
            break;
    }
}

static string Show(Expr? expr) => expr switch
{
    null => "*",
    ColumnRef c => c.Table is null ? c.Column : $"{c.Table}.{c.Column}",
    Literal l => l.Value.ToString() ?? "",
    Comparison c => $"{Show(c.Left)} {c.Op} {Show(c.Right)}",
    Conjunction c => string.Join(" AND ", c.Items.Select(Show)),
    OpaquePredicate o => $"<{o.Sql}>",
    _ => expr.GetType().Name
};

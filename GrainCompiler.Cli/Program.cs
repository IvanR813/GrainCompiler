using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;
using SqlParser;

// Upotreba: dotnet run --project GrainCompiler.Cli -- "SELECT ..."
// Bez argumenta se koristi primer sa 900 i 120.
var sql = args.Length > 0 ? args[0] : """
    SELECT c.id, SUM(o.amount), SUM(p.amount)
    FROM customer c
    JOIN orders o ON o.customer_id = c.id
    JOIN payments p ON p.customer_id = c.id
    GROUP BY c.id
    """;

using var connection = new SqliteConnection("Data Source=:memory:");
connection.Open();
using (var setup = connection.CreateCommand())
{
    setup.CommandText = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
        INSERT INTO customer VALUES (1, 'Ana');
        INSERT INTO orders   VALUES (1, 1, 100), (2, 1, 200);
        INSERT INTO payments VALUES (7, 1, 10), (8, 1, 20), (9, 1, 30);
        """;
    setup.ExecuteNonQuery();
}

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
using (var query = connection.CreateCommand())
{
    query.CommandText = sql;
    using var reader = query.ExecuteReader();
    while (reader.Read())
        Console.WriteLine(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i))));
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
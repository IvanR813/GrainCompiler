using GrainCompiler.Core.Explain;
using GrainCompiler.Core.Pipeline;
using Microsoft.Data.Sqlite;

// Upotreba:
//   grain <baza.db> <upit.sql>      [--mode explain|repair|reject] [--dbs 200] [--seed 1]
//   grain <baza.db> -e "SELECT ..." [opcije]
//   grain <sema.sql> <upit.sql>     [opcije]   (CREATE/INSERT skripta se izvrši u memoriji)
//   grain                           demo na ugrađenoj bazi
//
// Izlazni kod: 0 u redu, 1 problem, 2 odbijeno (reject), 3 nepodržano, 4 neispravan upit.
// U repair režimu na standardni izlaz ide SAMO ispravljen SQL (da može da se preusmeri u fajl),
// a izveštaj ide na standardni izlaz za greške.

try
{
    var options = Options.Parse(args);
    if (options is null)
    {
        Console.Error.WriteLine("Upotreba: grain <baza.db | sema.sql> (<upit.sql> | -e \"SQL\") [--mode explain|repair|reject] [--dbs N] [--seed N]");
        return 4;
    }

    using var db = options.DatabasePath is null ? Demo.Open() : OpenSource(options.DatabasePath);
    var pipeline = new GrainCompilerPipeline(new PipelineOptions { Databases = options.Databases, Seed = options.Seed });
    var result = pipeline.Compile(db, options.Sql);
    var report = ExplainFormatter.Format(result);

    if (options.Mode == CompileMode.Repair && result.Chosen is not null)
    {
        Console.Error.WriteLine(report);
        Console.WriteLine(result.Chosen.Candidate.Sql);
    }
    else
    {
        Console.WriteLine(report);
    }

    return result.ExitCode(options.Mode);
}
catch (Exception e) when (e is IOException or SqliteException or FormatException)
{
    Console.Error.WriteLine($"GREŠKA: {e.Message}");
    return 4;
}

static SqliteConnection OpenSource(string path)
{
    if (!File.Exists(path))
        throw new FileNotFoundException($"Fajl ne postoji: {Path.GetFullPath(path)}");
    if (path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
    {
        var memory = new SqliteConnection("Data Source=:memory:");
        memory.Open();
        using var setup = memory.CreateCommand();
        setup.CommandText = File.ReadAllText(path);
        setup.ExecuteNonQuery();
        return memory;
    }

    var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadOnly
    }.ToString());
    connection.Open();
    return connection;
}

sealed record Options(string? DatabasePath, string Sql, CompileMode Mode, int Databases, int Seed)
{
    public static Options? Parse(string[] args)
    {
        if (args.Length == 0)
            return new Options(null, Demo.Query, CompileMode.Repair, 200, 1);

        string? path = null, sql = null;
        var mode = CompileMode.Explain;
        int databases = 200, seed = 1;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-e" when i + 1 < args.Length: sql = args[++i]; break;
                case "--mode" when i + 1 < args.Length:
                    mode = args[++i] switch
                    {
                        "repair" => CompileMode.Repair,
                        "reject" => CompileMode.Reject,
                        _ => CompileMode.Explain
                    };
                    break;
                case "--dbs" when i + 1 < args.Length: databases = int.Parse(args[++i]); break;
                case "--seed" when i + 1 < args.Length: seed = int.Parse(args[++i]); break;
                default:
                    if (path is null) path = args[i];
                    else if (sql is null) sql = File.ReadAllText(args[i]);
                    else return null;
                    break;
            }
        }

        return path is null || sql is null ? null : new Options(path, sql, mode, databases, seed);
    }
}

static class Demo
{
    public const string Query = """
        SELECT c.name, SUM(o.amount) AS orders_total, SUM(p.amount) AS payments_total
        FROM customer c
        JOIN orders o ON o.customer_id = c.id
        JOIN payments p ON p.customer_id = c.id
        GROUP BY c.name
        """;

    public static SqliteConnection Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
            CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        return connection;
    }
}

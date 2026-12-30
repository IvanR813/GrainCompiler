using GrainCompiler.Core.Explain;
using GrainCompiler.Core.Pipeline;
using Microsoft.Data.Sqlite;

// Upotreba:
//   grain <baza.db> <upit.sql>      [opcije]
//   grain <baza.db> -e "SELECT ..." [opcije]
//   grain <sema.sql> <upit.sql>     [opcije]   (CREATE/INSERT skripta se izvrši u memoriji)
//   grain                           demo na ugrađenoj bazi
//
// Opcije:
//   --mode explain|repair|reject    šta raditi kad upit nije bezbedan (podrazumevano explain)
//   --json                          izveštaj kao JSON (za CI i skripte)
//   --discover-keys                 traži ključeve i u podacima
//   --key "tabela: kolona, kolona"  ključ koji ti tvrdiš; može više puta
//   --cost                          među proverenim popravkama biraj najjeftiniju
//   --dbs N, --seed N               broj test baza i početna vrednost generatora
//
// Izlazni kod: 0 u redu, 1 problem, 2 odbijeno (reject), 3 nepodržano, 4 neispravan upit ili poziv.
// U repair režimu bez --json na standardni izlaz ide SAMO ispravljen SQL (da može da se preusmeri u
// fajl), a izveštaj ide na standardni izlaz za greške.

Console.OutputEncoding = new System.Text.UTF8Encoding(false);   // da se č, ć i × vide i u Windows konzoli

Arguments arguments;
try
{
    arguments = Arguments.Parse(args);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine("Upotreba: grain <baza.db | sema.sql> (<upit.sql> | -e \"SQL\") [--mode explain|repair|reject] [--json] " +
                            "[--discover-keys] [--key \"tabela: kolona\"] [--cost] [--dbs N] [--seed N]");
    return 4;
}

SqliteConnection opened;
try
{
    opened = arguments.DatabasePath is null ? Demo.Open() : OpenSource(arguments.DatabasePath);
}
catch (SqliteException e)
{
    Console.Error.WriteLine($"Baza ne može da se otvori: {e.Message}");
    return 4;
}
using var db = opened;
var result = new GrainCompilerPipeline(arguments.Pipeline).Compile(db, arguments.Sql);

if (arguments.Json)
{
    Console.WriteLine(JsonReport.Write(result, arguments.Mode));
}
else if (arguments.Mode == CompileMode.Repair && result.Chosen is not null)
{
    Console.Error.WriteLine(ExplainFormatter.Format(result));
    Console.WriteLine(result.Chosen.Candidate.Sql);
}
else
{
    Console.WriteLine(ExplainFormatter.Format(result));
}

return result.ExitCode(arguments.Mode);

static SqliteConnection OpenSource(string path)
{
    if (path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
    {
        var memory = new SqliteConnection("Data Source=:memory:");
        memory.Open();
        using var setup = memory.CreateCommand();
        setup.CommandText = File.ReadAllText(path);
        setup.ExecuteNonQuery();
        return memory;
    }

    var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly };
    var connection = new SqliteConnection(builder.ToString());
    connection.Open();
    return connection;
}

/// Pročitani argumenti komandne linije.
sealed class Arguments
{
    public string? DatabasePath { get; private set; }
    public string Sql { get; private set; } = "";
    public CompileMode Mode { get; private set; } = CompileMode.Explain;
    public bool Json { get; private set; }
    public PipelineOptions Pipeline { get; private set; } = new();

    public static Arguments Parse(string[] args)
    {
        var result = new Arguments();
        if (args.Length == 0)
        {
            result.Sql = Demo.Query;
            result.Mode = CompileMode.Repair;
            return result;
        }

        string? sql = null;
        var databases = 200;
        var seed = 1;
        var discoverKeys = false;
        var chooseByCost = false;
        var keys = new Dictionary<string, List<string[]>>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length; i++)
        {
            // Vrednost opcije je sledeći argument; i se pomera da ga petlja ne bi pročitala još jednom.
            string Next()
            {
                if (i + 1 >= args.Length) throw new ArgumentException($"Opcija {args[i]} traži vrednost.");
                i++;
                return args[i];
            }

            switch (args[i])
            {
                case "-e": sql = Next(); break;
                case "--mode": result.Mode = ParseMode(Next()); break;
                case "--json": result.Json = true; break;
                case "--discover-keys": discoverKeys = true; break;
                case "--cost": chooseByCost = true; break;
                case "--dbs": databases = ParseNumber(Next()); break;
                case "--seed": seed = ParseNumber(Next()); break;
                case "--key": AddKey(keys, Next()); break;
                default:
                    if (args[i].StartsWith("--")) throw new ArgumentException($"Nepoznata opcija {args[i]}.");
                    if (result.DatabasePath is null) result.DatabasePath = args[i];
                    else if (sql is null) sql = ReadFile(args[i]);
                    else throw new ArgumentException($"Višak argumenata: {args[i]}");
                    break;
            }
        }

        if (result.DatabasePath is null || sql is null) throw new ArgumentException("Nedostaje baza ili upit.");
        if (!File.Exists(result.DatabasePath)) throw new ArgumentException($"Baza ne postoji: {result.DatabasePath}");

        result.Sql = sql;
        result.Pipeline = new PipelineOptions
        {
            Databases = databases,
            Seed = seed,
            DiscoverKeys = discoverKeys,
            ChooseByCost = chooseByCost,
            DeclaredKeys = keys.Count == 0
                ? null
                : keys.ToDictionary(k => k.Key, k => (IReadOnlyList<string[]>)k.Value, StringComparer.OrdinalIgnoreCase)
        };
        return result;
    }

    private static CompileMode ParseMode(string text) => text switch
    {
        "explain" => CompileMode.Explain,
        "repair" => CompileMode.Repair,
        "reject" => CompileMode.Reject,
        _ => throw new ArgumentException($"Nepoznat režim '{text}'.")   // tiho vraćanje na explain bi u CI-ju bilo opasno
    };

    private static int ParseNumber(string text) =>
        int.TryParse(text, out var number) && number > 0
            ? number
            : throw new ArgumentException($"Očekivan je pozitivan broj, dobijeno '{text}'.");

    private static string ReadFile(string path) =>
        File.Exists(path) ? File.ReadAllText(path) : throw new ArgumentException($"Fajl sa upitom ne postoji: {path}");

    /// "region: code" ili "items: order_id, product_id".
    private static void AddKey(Dictionary<string, List<string[]>> keys, string text)
    {
        var colon = text.IndexOf(':');
        var columns = colon < 0
            ? []
            : text[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (columns.Length == 0)
            throw new ArgumentException($"--key očekuje \"tabela: kolona, kolona\", dobijeno \"{text}\".");

        var table = text[..colon].Trim();
        if (!keys.ContainsKey(table)) keys[table] = [];
        keys[table].Add(columns);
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

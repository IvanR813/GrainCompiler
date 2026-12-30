using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.Pipeline;

/// <summary>
/// Nasumični upiti nad šemom sa NULL kolonama, složenim ključem, UNIQUE kolonom koja dozvoljava NULL i
/// tabelom bez ključa. Za svaki upit dve tvrdnje, proverene NEZAVISNIM verifikatorom (drugi seed, više baza):
///   1. ako je ishod Safe, originalni upit se nikad ne razlikuje od orakla;
///   2. svaki kandidat koji je pipeline predložio nikad se ne razlikuje od orakla.
/// </summary>
public class RandomizedPipelineTests
{
    private const string Schema = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, region_id INTEGER, name TEXT NOT NULL);
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER REFERENCES customer(id), amount INTEGER);
        CREATE TABLE product  (id INTEGER PRIMARY KEY, price INTEGER);
        CREATE TABLE items    (order_id INTEGER NOT NULL REFERENCES orders(id), product_id INTEGER NOT NULL REFERENCES product(id),
                               qty INTEGER, PRIMARY KEY (order_id, product_id));
        CREATE TABLE profile  (id INTEGER PRIMARY KEY, customer_id INTEGER UNIQUE REFERENCES customer(id), points INTEGER);
        CREATE TABLE code     (k INT PRIMARY KEY, v INTEGER);
        CREATE TABLE loose    (k INTEGER, v INTEGER);
        """;

    private static readonly Dictionary<string, string[]> Columns = new()
    {
        ["customer"] = ["id", "region_id", "name"], ["orders"] = ["id", "customer_id", "amount"],
        ["payments"] = ["id", "customer_id", "amount"], ["product"] = ["id", "price"],
        ["items"] = ["order_id", "product_id", "qty"], ["profile"] = ["id", "customer_id", "points"],
        ["code"] = ["k", "v"], ["loose"] = ["k", "v"]
    };

    public static int PipelineDatabases = 60;

    private static readonly string[] Functions = ["SUM", "SUM", "COUNT", "AVG", "MIN", "MAX", "COUNT DISTINCT", "SUM DISTINCT"];

    [Fact]
    public void RandomQueries_SafeIsSound_AndEveryCandidatePasses() => Run(queries: 120, seed: 7);

    public static (int Total, int Safe, int Hazard, int Repaired, int PreAggregation) Run(int queries, int seed)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using (var cmd = db.CreateCommand()) { cmd.CommandText = Schema; cmd.ExecuteNonQuery(); }
        var catalog = SchemaCatalog.FromSqlite(db);
        var pipeline = new GrainCompilerPipeline(new PipelineOptions { Databases = PipelineDatabases, Seed = seed });
        var random = new Random(seed);

        int total = 0, safe = 0, hazard = 0, repaired = 0, preAggregation = 0; var byStrategy = new Dictionary<string, int>(); int confirmed = 0;
        while (total < queries)
        {
            var sql = RandomQuery(random);
            var result = pipeline.Compile(db, sql);
            if (result.Status is CompileStatus.Invalid or CompileStatus.Unsupported) continue;
            total++;

            // Nezavisna provera: drugačiji seed i više baza nego u pipeline-u.
            var statement = new SqlFrontend().Parse(sql);
            var plan = new RelNodeBuilder().Build(statement);
            var verifier = new Verifier(new TestDatabaseFactory(db, catalog), new Oracle(statement, plan, catalog),
                                        catalog, databases: 150, seed: seed * 1000 + total);

            if (result.Status == CompileStatus.Safe)
            {
                safe++;
                var check = verifier.Check(sql);
                Assert.True(check.Status == VerificationStatus.Pass, $"Safe, a pogrešno:\n{sql}\n{check.Counterexample}");
            }

            if (result.Status == CompileStatus.Hazard) hazard++;
            if (result.OriginalCheck?.Status == VerificationStatus.Counterexample) confirmed++;
            if (result.Chosen is not null) repaired++;

            foreach (var candidate in result.Candidates)
            {
                if (candidate.Candidate.Strategy == "pre-agregacija") preAggregation++;
                byStrategy[candidate.Candidate.Strategy] = byStrategy.GetValueOrDefault(candidate.Candidate.Strategy) + 1;
                var check = verifier.Check(candidate.Candidate.Sql);
                Assert.True(check.Status == VerificationStatus.Pass,
                    $"Kandidat '{candidate.Candidate.Strategy}' pogrešan:\n{sql}\n---\n{candidate.Candidate.Sql}\n" +
                    $"{check.Counterexample?.Data}\n{check.Counterexample?.Expected} / {check.Counterexample?.Actual} {check.Error}");
            }
        }

        Console.WriteLine($"  fan-out potvrđen kontraprimerom: {confirmed}/{hazard}; kandidati po strategiji: " + string.Join(", ", byStrategy.Select(kv => $"{kv.Key} {kv.Value}")));
        return (total, safe, hazard, repaired, preAggregation);
    }

    private static string RandomQuery(Random random)
    {
        var names = Columns.Keys.ToArray();
        var tables = new List<string> { names[random.Next(names.Length)] };
        var count = random.Next(1, 4);
        var from = $"{tables[0]} t0";

        string Col(int i) => $"t{i}.{Columns[tables[i]][random.Next(Columns[tables[i]].Length)]}";
        string NumCol(int i)
        {
            var options = Columns[tables[i]].Where(c => c != "name").ToArray();
            return $"t{i}.{options[random.Next(options.Length)]}";
        }

        for (var i = 1; i <= count; i++)
        {
            tables.Add(names[random.Next(names.Length)]);
            var join = random.Next(3) == 0 ? "LEFT JOIN" : "JOIN";
            from += $" {join} {tables[i]} t{i} ON {NumCol(i)} = {NumCol(random.Next(i))}";
            if (random.Next(5) == 0) from += $" AND {NumCol(i)} = {random.Next(1, 4)}";
            if (random.Next(4) == 0) from += $" AND {NumCol(i)} = {NumCol(random.Next(i))}";
        }

        var where = new List<string>();
        while (random.Next(3) == 0 && where.Count < 2) where.Add($"{NumCol(random.Next(tables.Count))} = {random.Next(1, 4)}");
        if (random.Next(4) == 0) where.Add($"{NumCol(random.Next(tables.Count))} > 1");

        var keys = Enumerable.Range(0, random.Next(0, 3)).Select(_ => Col(random.Next(tables.Count))).Distinct().ToList();

        var aggregates = new List<string>();
        for (var a = random.Next(1, 4); a > 0; a--)
        {
            var function = Functions[random.Next(Functions.Length)];
            var column = random.Next(4) == 0
                ? $"{NumCol(random.Next(tables.Count))} * {NumCol(random.Next(tables.Count))}"
                : NumCol(random.Next(tables.Count));
            aggregates.Add(function.Contains(' ')
                ? $"{function.Split(' ')[0]}(DISTINCT {column})"
                : $"{function}({column})");
        }

        var select = string.Join(", ", keys.Concat(aggregates));
        var sql = $"SELECT {select} FROM {from}";
        if (where.Count > 0) sql += " WHERE " + string.Join(" AND ", where);
        if (keys.Count > 0) sql += " GROUP BY " + string.Join(", ", keys);
        return sql;
    }
}

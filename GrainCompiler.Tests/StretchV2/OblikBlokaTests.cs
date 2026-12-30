using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Rewrite;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.StretchV2;

// Stavka 3: HAVING, ORDER BY, LIMIT, izrazi nad agregatima i kolone koje zavise od ključa grupe.
public class OblikBlokaTests
{
    internal const string Shop = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL, region_id INTEGER, email TEXT UNIQUE);
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, amount INTEGER NOT NULL, status TEXT NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, amount INTEGER NOT NULL);
        """;

    private const string OneBranch = " FROM customer c JOIN orders o ON o.customer_id = c.id";
    private const string TwoBranches = OneBranch + " JOIN payments p ON p.customer_id = c.id";

    private static SqliteConnection Open(string data = "")
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = Shop + data;
        cmd.ExecuteNonQuery();
        return db;
    }

    private static CompileResult Compile(string sql)
    {
        using var db = Open();
        return new GrainCompilerPipeline(new PipelineOptions { Databases = 80 }).Compile(db, sql);
    }

    // ---- S9: kolona koju ključ grupe određuje

    [Theory]
    [InlineData("SELECT c.name, SUM(o.amount)" + OneBranch + " GROUP BY c.id", CompileStatus.Safe)]            // c.id određuje c.name
    [InlineData("SELECT c.name, SUM(o.amount)" + OneBranch + " GROUP BY o.customer_id", CompileStatus.Safe)]  // preko jednakosti iz ON
    [InlineData("SELECT c.id, SUM(o.amount)" + OneBranch + " GROUP BY c.name", CompileStatus.Unsupported)]    // isto ime mogu imati dva kupca
    [InlineData("SELECT o.id, MAX(o.amount)" + OneBranch + " GROUP BY c.id", CompileStatus.Unsupported)]
    [InlineData("SELECT c.name, SUM(o.amount)" + OneBranch + " WHERE c.id = 1", CompileStatus.Unsupported)]   // bez GROUP BY
    public void ColumnDeterminedByGroupKey(string sql, CompileStatus expected) => Assert.Equal(expected, Compile(sql).Status);

    // ---- HAVING, ORDER BY, LIMIT, izrazi

    [Fact]
    public void AggregateInsideFunction_IsNotMissed()
    {
        var result = Compile("SELECT ROUND(SUM(o.amount), 2)" + TwoBranches);
        Assert.Equal(CompileStatus.Hazard, result.Status);
        Assert.Equal(VerificationStatus.Pass, result.Chosen!.Outcome.Status);
    }

    [Theory]
    [InlineData("SELECT c.id, SUM(o.amount)" + OneBranch + " GROUP BY c.id HAVING SUM(o.amount) > 2")]
    [InlineData("SELECT c.id" + OneBranch + " GROUP BY c.id ORDER BY SUM(o.amount) DESC LIMIT 1")]
    [InlineData("SELECT c.name AS n, SUM(o.amount) AS s" + OneBranch + " GROUP BY n HAVING s > 1 ORDER BY s DESC, 1")]
    [InlineData("SELECT ROUND(CAST(SUM(o.amount) AS REAL) / COUNT(*), 2)" + " FROM orders o")]
    [InlineData("SELECT SUM(CASE WHEN o.status = 'a' THEN 1 ELSE 0 END) * 100.0 / COUNT(o.id)" + OneBranch)]
    [InlineData("SELECT CASE WHEN SUM(o.amount) > 3 THEN 'vise' ELSE 'manje' END, c.id" + OneBranch + " GROUP BY 2")]
    [InlineData("SELECT c.name" + OneBranch + " ORDER BY o.amount DESC LIMIT 3")]                               // bez agregata
    [InlineData("SELECT * FROM (SELECT o.*, c.name AS cn" + OneBranch + ") x")]
    public void Safe(string sql) => Assert.Equal(CompileStatus.Safe, Compile(sql).Status);

    [Theory]
    [InlineData("SELECT c.name, SUM(o.amount) * 1.0 / COUNT(o.id) AS prosek" + TwoBranches + " GROUP BY c.id HAVING SUM(o.amount) > 1 ORDER BY SUM(p.amount) DESC LIMIT 2")]
    [InlineData("SELECT c.id, SUM(o.amount) AS s" + TwoBranches + " GROUP BY c.id ORDER BY s DESC LIMIT 2")]
    [InlineData("WITH t AS (SELECT c.region_id, SUM(o.amount) - SUM(p.amount) AS d" + TwoBranches + " GROUP BY c.region_id HAVING COUNT(o.id) > 1) SELECT MAX(d) FROM t")]
    [InlineData("SELECT SUM(CASE WHEN o.status = 'a' THEN o.amount ELSE 0 END)" + TwoBranches)]
    [InlineData("SELECT 100.0 * SUM(IIF(o.status = 'a', 1, 0)) / COUNT(o.id)" + TwoBranches)]
    public void FanOut_IsRepaired(string sql)
    {
        var result = Compile(sql);
        Assert.Equal(CompileStatus.Hazard, result.Status);
        Assert.Equal(VerificationStatus.Counterexample, result.OriginalCheck!.Status);
        Assert.NotEmpty(result.Candidates);
        Assert.All(result.Candidates, c => Assert.Equal(VerificationStatus.Pass, c.Outcome.Status));
    }

    [Fact]
    public void RepairedQuery_KeepsOrderLimitAndColumns()
    {
        const string data = """
            INSERT INTO customer VALUES (1, 'Ana', 1, 'a'), (2, 'Marko', 1, 'b'), (3, 'Jelena', 2, 'c');
            INSERT INTO orders VALUES (1, 1, 10, 'x'), (2, 1, 20, 'x'), (3, 2, 50, 'x'), (4, 3, 5, 'x');
            INSERT INTO payments VALUES (1, 1, 1), (2, 1, 1), (3, 1, 1), (4, 2, 9), (5, 3, 2);
            """;
        const string sql = "SELECT c.name, SUM(o.amount) AS ukupno" + TwoBranches +
                           " GROUP BY c.id HAVING SUM(p.amount) > 0 ORDER BY SUM(p.amount) DESC LIMIT 2";
        using var db = Open(data);
        var result = new GrainCompilerPipeline(new PipelineOptions { Databases = 60 }).Compile(db, sql);

        var rows = ResultSet.Run(db, result.Chosen!.Candidate.Sql).Rows;
        Assert.Equal(["Marko|50", "Ana|30"], rows.Select(r => string.Join("|", r)));   // bez skrivene kolone za sortiranje
    }

    [Theory]
    [InlineData("SELECT c.id, SUM(o.amount)" + OneBranch + " GROUP BY c.id HAVING SUM(o.amount) > (SELECT 1)")]
    [InlineData("SELECT random(), o.id FROM orders o")]
    [InlineData("SELECT GROUP_CONCAT(o.status) FROM orders o")]
    [InlineData("SELECT o.id FROM orders o LIMIT 1 + 1")]
    [InlineData("SELECT x.id FROM (SELECT id FROM orders ORDER BY amount LIMIT 3) x")]
    [InlineData("SELECT c.id, SUM(o.amount)" + OneBranch + " GROUP BY c.id ORDER BY 9")]
    public void Unsupported_IsLoud(string sql) =>
        Assert.Contains(Compile(sql).Status, new[] { CompileStatus.Unsupported, CompileStatus.Invalid });
}

/// <summary>
/// Nasumični upiti sa izrazima nad agregatima, HAVING, ORDER BY i LIMIT. Pored uobičajene dve tvrdnje, i treća:
/// naš zapis upita po blokovima vraća ISTO što i tekst koji je korisnik napisao. Bez nje bismo mogli
/// savršeno da proverimo pogrešno pročitan upit.
/// </summary>
public class NasumicniOblikTests
{
    [Fact]
    public void RandomShapes_SameMeaning_AndEveryCandidatePasses() => Run(queries: 80, seed: 3);

    public static string Run(int queries, int seed)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using (var cmd = db.CreateCommand()) { cmd.CommandText = OblikBlokaTests.Shop; cmd.ExecuteNonQuery(); }
        var catalog = SchemaCatalog.FromSqlite(db);
        var factory = new TestDatabaseFactory(db, catalog);
        var pipeline = new GrainCompilerPipeline(new PipelineOptions { Databases = 40, Seed = seed });
        var random = new Random(seed);
        int total = 0, safe = 0, hazard = 0, unknown = 0, confirmed = 0, skipped = 0, candidates = 0;

        while (total < queries)
        {
            var sql = RandomQuery(random, out var fullyOrdered);
            var result = pipeline.Compile(db, sql);
            Assert.True(result.Status != CompileStatus.Invalid, sql + "\n" + result.Error);
            if (result.Status == CompileStatus.Unsupported) { skipped++; continue; }
            total++;
            // Svaki upit ovde ima agregat, pa mora imati i presudu. (Jednom je SUM unutar ROUND ostao neprimećen.)
            Assert.True(result.Verdicts.Count > 0, "Nijedna presuda:\n" + sql);

            // 1. Isto značenje: korisnikov tekst i naš zapis, na istim bazama. Uz LIMIT samo ako je redosled potpun.
            var blocks = result.Blocks;
            var ours = QueryComposer.Compose(blocks, b => SqlWriter.Query(b.Plan), forCheck: false);
            if (fullyOrdered || !sql.Contains("LIMIT"))
            {
                var dataRandom = new Random(seed * 31 + total);
                for (var i = 0; i < 40; i++)
                {
                    using var test = factory.CreateRandom(dataRandom);
                    var (expected, actual) = (ResultSet.Run(test, sql), ResultSet.Run(test, ours));
                    Assert.True(expected.SameAs(actual), $"Drugačije značenje:\n{sql}\n---\n{ours}\n{factory.Dump(test)}\n{expected} / {actual}");
                }
            }

            // 2. i 3. Bezbedan upit i svaka popravka prema tačnom rezultatu.
            var verifier = new Verifier(factory, new Oracle(new SqlFrontend().Parse(sql), catalog), catalog, databases: 100, seed: seed * 1000 + total);
            if (result.Status == CompileStatus.Safe)
            {
                safe++;
                var check = verifier.Check(QueryComposer.Compose(blocks, b => SqlWriter.Query(b.Plan), forCheck: true));
                Assert.True(check.Status == VerificationStatus.Pass, $"Safe, a pogrešno:\n{sql}\n{check.Counterexample} {check.Error}");
            }
            if (result.Status == CompileStatus.Hazard) hazard++;
            if (result.Status == CompileStatus.Unknown) unknown++;
            if (result.OriginalCheck?.Status == VerificationStatus.Counterexample) confirmed++;
            Assert.True(result.OriginalCheck?.Status != VerificationStatus.Error, sql + "\n" + result.OriginalCheck?.Error);
            foreach (var candidate in result.Candidates)
            {
                candidates++;
                var check = verifier.Check(candidate.Candidate.CheckedSql);
                Assert.True(check.Status == VerificationStatus.Pass,
                    $"Kandidat '{candidate.Candidate.Strategy}' pogrešan:\n{sql}\n---\n{candidate.Candidate.CheckedSql}\n" +
                    $"{check.Counterexample?.Data}\n{check.Counterexample?.Expected} / {check.Counterexample?.Actual} {check.Error}");
                using var empty = factory.CreateEmpty();
                ResultSet.Run(empty, candidate.Candidate.Sql);   // i upit za korisnika mora da se izvrši
            }
        }
        return $"bezbedno {safe}, fan-out {hazard} (potvrđeno {confirmed}), nepoznato {unknown}, kandidata {candidates}, preskočeno {skipped}";
    }

    private static string RandomQuery(Random random, out bool fullyOrdered)
    {
        T Pick<T>(params T[] options) => options[random.Next(options.Length)];

        var from = "customer c " + Pick("JOIN", "JOIN", "LEFT JOIN") + " orders o ON o.customer_id = c.id";
        var hasPayments = random.Next(2) == 0;
        if (hasPayments) from += $" {Pick("JOIN", "LEFT JOIN")} payments p ON p.customer_id = c.id";
        string Num() => Pick("o.amount", "o.id", "c.region_id", hasPayments ? "p.amount" : "o.amount");
        string Aggregate() => Pick(
            $"SUM({Num()})", $"COUNT({Num()})", $"AVG({Num()})", $"MAX({Num()})", $"COUNT(DISTINCT {Num()})", "COUNT(*)",
            $"SUM(CASE WHEN o.status = 'a' THEN {Num()} ELSE 0 END)", $"SUM(COALESCE({Num()}, 1))", $"COUNT(IIF(o.status = 'b', 1, NULL))");
        string Over() => Pick(Aggregate(), $"{Aggregate()} * 1.0 / {Aggregate()}", $"ROUND({Aggregate()} + {Aggregate()}, 1)",
            $"CASE WHEN {Aggregate()} > 2 THEN 'v' ELSE 'm' END", $"COALESCE({Aggregate()}, 0) - 1");

        var key = Pick("c.id", "c.id", "c.region_id", "o.customer_id", "c.email", "");
        var items = new List<string>();
        if (key != "")
        {
            items.Add(key + Pick("", " AS kljuc"));
            if (random.Next(2) == 0) items.Add(Pick("c.name", "c.email", "c.region_id"));
        }
        items.Add(Over() + " AS v1");
        if (random.Next(2) == 0) items.Add(Over());

        var sql = $"SELECT {string.Join(", ", items)} FROM {from}";
        if (random.Next(4) == 0) sql += $" WHERE {Num()} {Pick("=", ">")} {random.Next(1, 4)}";
        if (key != "") sql += " GROUP BY " + (random.Next(4) == 0 ? "1" : key);
        if (random.Next(3) == 0) sql += $" HAVING {Pick(Aggregate(), "v1")} {Pick(">", "<", "=")} {random.Next(1, 5)}";

        fullyOrdered = random.Next(2) == 0;
        if (fullyOrdered) sql += " ORDER BY " + string.Join(", ", items.Select((_, i) => $"{i + 1}{Pick("", " DESC")}"));
        else if (random.Next(2) == 0) sql += $" ORDER BY {Pick(Aggregate(), "v1", Over())} {Pick("", "DESC")}";
        if (random.Next(3) == 0) sql += $" LIMIT {random.Next(1, 4)}" + Pick("", " OFFSET 1");
        return sql;
    }
}

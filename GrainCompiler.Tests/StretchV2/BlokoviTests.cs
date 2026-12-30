using SqlParser;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Explain;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.StretchV2;

// Stavka 2: WITH delovi i podupiti u FROM/JOIN delu.
public class BlokoviTests
{
    private const string Shop = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL, region_id INTEGER, credit INTEGER NOT NULL);
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, amount INTEGER NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, amount INTEGER NOT NULL, method TEXT NOT NULL);
        CREATE TABLE nocase   (code TEXT PRIMARY KEY COLLATE NOCASE, v INTEGER);
        CREATE TABLE base     (id INTEGER PRIMARY KEY, v INTEGER NOT NULL);
        CREATE TABLE extra    (id INTEGER PRIMARY KEY, base_id INTEGER NOT NULL);
        """;

    private static SqliteConnection Open()
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = Shop;
        cmd.ExecuteNonQuery();
        return db;
    }

    private static CompileResult Compile(string sql)
    {
        using var db = Open();
        return new GrainCompilerPipeline(new PipelineOptions { Databases = 80 }).Compile(db, sql);
    }

    private static IReadOnlyList<AnalyzedBlock> Analyze(string sql)
    {
        using var db = Open();
        return QueryAnalyzer.Analyze(new SqlFrontend().Parse(sql), SchemaCatalog.FromSqlite(db));
    }

    private static string KeysOf(string sql, int block = 0) =>
        string.Join(" ", Analyze(sql)[block].Output!.Keys.Select(k => "{" + string.Join(",", k.Columns) + "}"));

    // ---- rastavljanje

    [Fact]
    public void Splitter_LiftsSubqueries_BeforeTheBlockThatUsesThem()
    {
        var blocks = BlockSplitter.Split(new SqlFrontend().Parse("""
            WITH a AS (SELECT x.id FROM (SELECT id FROM orders) x)
            SELECT d.id FROM a JOIN (SELECT id FROM customer) AS d ON d.id = a.id
            """));

        Assert.Equal(["x_podupit", "a", "d_podupit", BlockSplitter.MainName], blocks.Select(b => b.Name));
        Assert.Equal("SELECT d.id FROM a JOIN \"d_podupit\" AS \"d\" ON d.id = a.id", blocks[^1].Statement.Query.ToSql());
    }

    // ---- ključevi rezultata

    [Theory]
    [InlineData("SELECT customer_id, SUM(amount) AS s FROM orders GROUP BY customer_id", "{customer_id}")]
    [InlineData("SELECT SUM(amount) AS s FROM orders", "{}")]                                            // tačno jedan red
    [InlineData("SELECT DISTINCT customer_id FROM payments", "{customer_id}")]
    [InlineData("SELECT id, amount FROM orders", "{id}")]
    [InlineData("SELECT customer_id, amount FROM orders", "")]                                           // ključ nije izabran
    [InlineData("SELECT o.id AS oid, c.name FROM orders o JOIN customer c ON c.id = o.customer_id", "{oid}")]
    [InlineData("SELECT o.id AS oid, p.id AS pid FROM orders o JOIN payments p ON p.customer_id = o.customer_id", "{oid,pid}")]
    [InlineData("SELECT c.id, c.name, SUM(o.amount) AS s FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id, c.name", "{id}")]
    [InlineData("SELECT customer_id, method, SUM(amount) AS s FROM payments GROUP BY customer_id, method", "{customer_id,method}")]
    [InlineData("SELECT method, SUM(amount) AS s FROM payments WHERE customer_id = 7 GROUP BY customer_id, method", "{method}")]
    public void DerivedKeys(string block, string expected) =>
        Assert.Equal(expected, KeysOf($"WITH b AS ({block}) SELECT 1 AS one FROM b".Replace("SELECT 1 AS one", "SELECT COUNT(*)")));

    // ---- presude

    [Fact]
    public void AggregatesInSeparateBlocks_AreSafe()
    {
        // Ovo je ispravan način da se napiše upit sa dve grane. sqlsure ovde ne kaže ništa, jer spoj sa WITH delom preskače.
        var result = Compile("""
            WITH o AS (SELECT customer_id, SUM(amount) AS total FROM orders GROUP BY customer_id),
                 p AS (SELECT customer_id, SUM(amount) AS total FROM payments GROUP BY customer_id)
            SELECT c.name, SUM(o.total), SUM(p.total)
            FROM customer c JOIN o ON o.customer_id = c.id JOIN p ON p.customer_id = c.id
            GROUP BY c.name
            """);
        Assert.Equal(CompileStatus.Safe, result.Status);
    }

    [Fact]
    public void BlockWithFinerGrain_CausesFanOut_AndIsRepaired()
    {
        // p ima red po (kupac, način plaćanja), pa se zbir porudžbina ponavlja za svaki način.
        var result = Compile("""
            WITH o AS (SELECT customer_id, SUM(amount) AS total FROM orders GROUP BY customer_id),
                 p AS (SELECT customer_id, method, SUM(amount) AS paid FROM payments GROUP BY customer_id, method)
            SELECT c.id, SUM(o.total) AS ordered, SUM(p.paid) AS paid
            FROM customer c JOIN o ON o.customer_id = c.id JOIN p ON p.customer_id = c.id
            GROUP BY c.id
            """);

        Assert.Equal(CompileStatus.Hazard, result.Status);
        Assert.Equal(["Safe", "Safe", "FanOut", "Safe"], result.Verdicts.Select(v => v.Kind.ToString()));
        Assert.Equal(VerificationStatus.Counterexample, result.OriginalCheck!.Status);
        Assert.NotNull(result.Chosen);
        Assert.StartsWith("WITH o AS (", result.Chosen!.Candidate.Sql);
    }

    [Fact]
    public void FanOutInsideBlock_IsFound_AndRepairedInPlace()
    {
        var result = Compile("""
            SELECT d.region_id, SUM(d.total) AS total
            FROM (SELECT c.id, c.region_id, SUM(o.amount) AS total
                  FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id
                  GROUP BY c.id, c.region_id) AS d
            GROUP BY d.region_id
            """);

        Assert.Equal(["podupit d", "glavni upit"], result.Verdicts.Select(v => v.Block));
        Assert.Equal([VerdictKind.FanOut, VerdictKind.Safe], result.Verdicts.Select(v => v.Kind));
        Assert.NotNull(result.Chosen);
        Assert.Contains("(podupit d)", ExplainFormatter.Format(result));
    }

    [Fact]
    public void FanOutInTwoBlocks_WholeQueryIsRepaired_EvenWhenMainStartsWithWith()
    {
        var result = Compile("""
            WITH t AS (SELECT c.id, SUM(o.amount) AS total
                       FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id
                       GROUP BY c.id)
            SELECT SUM(t.total) AS total, COUNT(p.id) AS n FROM t JOIN payments p ON p.customer_id = t.id
            """);
        Assert.Equal(2, result.Verdicts.Count(v => v.Kind == VerdictKind.FanOut));
        Assert.All(result.Candidates, c => Assert.Equal(VerificationStatus.Pass, c.Outcome.Status));
        Assert.Contains(result.Candidates, c => c.Candidate.Sql.Contains("SELECT * FROM (\n  WITH gc_base"));
    }

    [Fact]
    public void ValueRepeatedInsideBlock_IsNotCalledSafe()
    {
        // j ima po red za svaku kombinaciju porudžbina-uplata. Spoljni upit ima samo jednu tabelu i izgleda bezazleno.
        const string block = "WITH j AS (SELECT o.id, o.amount, p.method FROM orders o JOIN payments p ON p.customer_id = o.customer_id) ";

        var sum = Compile(block + "SELECT SUM(j.amount) FROM j");
        Assert.Equal(CompileStatus.Unknown, sum.Status);
        Assert.Contains("ponovljena već u bloku", sum.Verdicts[0].Explanation);

        Assert.Equal(CompileStatus.Safe, Compile(block + "SELECT MAX(j.amount), COUNT(DISTINCT j.id) FROM j").Status);
        // Ista stvar preko još jednog bloka, i kad se ponavljanje krije u GROUP BY.
        Assert.Equal(CompileStatus.Unknown, Compile(block + ", k AS (SELECT amount AS a FROM j) SELECT SUM(k.a) FROM k").Status);
        Assert.Equal(CompileStatus.Unknown, Compile("""
            SELECT SUM(d.credit) FROM (SELECT c.id, c.credit, p.method, SUM(p.amount) AS s FROM customer c
              JOIN payments p ON p.customer_id = c.id GROUP BY c.id, c.credit, p.method) d
            """).Status);
    }

    [Fact]
    public void TableNamedBase_IsNotShadowedByRepair()
    {
        // Ranije se WITH deo popravke zvao "base", pa bi ovaj upit čitao sam sebe.
        var result = Compile("SELECT SUM(b.v) FROM base b JOIN extra e ON e.base_id = b.id");
        Assert.All(result.Candidates, c => Assert.Equal(VerificationStatus.Pass, c.Outcome.Status));
        Assert.Contains(result.Candidates, c => c.Candidate.Strategy == "izbacivanje duplikata po ključu");
    }

    // ---- glasno odbijanje

    [Theory]
    [InlineData("WITH RECURSIVE n AS (SELECT id FROM orders) SELECT COUNT(*) FROM n", "Rekurzivni")]
    [InlineData("WITH orders AS (SELECT id FROM customer) SELECT COUNT(*) FROM orders", "isto ime kao tabela")]
    [InlineData("WITH a AS (SELECT SUM(amount) FROM orders) SELECT COUNT(*) FROM a", "Dodaj AS")]
    [InlineData("WITH a AS (SELECT id, amount AS id FROM orders) SELECT COUNT(*) FROM a", "dve kolone")]
    [InlineData("WITH a AS (SELECT id FROM orders UNION SELECT id FROM customer) SELECT COUNT(*) FROM a", "UNION")]
    [InlineData("WITH a AS (SELECT code FROM nocase) SELECT COUNT(*) FROM a", "kolaciju")]
    [InlineData("SELECT SUM(amount) FROM (SELECT amount FROM orders)", "alias")]
    public void Unsupported_IsLoud(string sql, string reason)
    {
        var result = Compile(sql);
        Assert.Equal(CompileStatus.Unsupported, result.Status);
        Assert.Contains(reason, result.Error);
    }

    [Fact]
    public void ColumnNamesFromWithHeader_AreUsed() =>
        Assert.Equal("{kupac}", KeysOf("WITH a(kupac, zbir) AS (SELECT customer_id, SUM(amount) FROM orders GROUP BY customer_id) SELECT SUM(zbir) FROM a"));
}

/// <summary>
/// Nasumični upiti od 1-3 bloka. Kasniji blokovi čitaju i prave tabele i ranije blokove, a blokovi su
/// čas grupisani, čas DISTINCT, čas običan spoj. Tvrdnje su iste kao u RandomizedPipelineTests.
/// </summary>
public class NasumicniBlokoviTests
{
    private const string Schema = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, region_id INTEGER, name TEXT NOT NULL);
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, amount INTEGER NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER, amount INTEGER);
        CREATE TABLE items    (order_id INTEGER NOT NULL, product_id INTEGER NOT NULL, qty INTEGER, PRIMARY KEY (order_id, product_id));
        CREATE TABLE profile  (id INTEGER PRIMARY KEY, customer_id INTEGER UNIQUE, points INTEGER);
        CREATE TABLE loose    (k INTEGER, v INTEGER);
        """;

    [Fact]
    public void RandomBlocks_SafeIsSound_AndEveryCandidatePasses() => Run(queries: 80, seed: 5);

    public static string Run(int queries, int seed)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using (var cmd = db.CreateCommand()) { cmd.CommandText = Schema; cmd.ExecuteNonQuery(); }
        var catalog = SchemaCatalog.FromSqlite(db);
        var pipeline = new GrainCompilerPipeline(new PipelineOptions { Databases = 40, Seed = seed });
        var random = new Random(seed);
        var counts = new Dictionary<CompileStatus, int>();
        int total = 0, confirmed = 0, candidates = 0, skipped = 0, repeated = 0;

        while (total < queries)
        {
            var sql = RandomQuery(random);
            var result = pipeline.Compile(db, sql);
            Assert.True(result.Status != CompileStatus.Invalid, sql + "\n" + result.Error);
            if (result.Status == CompileStatus.Unsupported) { skipped++; continue; }
            total++;
            counts[result.Status] = counts.GetValueOrDefault(result.Status) + 1;
            if (result.OriginalCheck?.Status == VerificationStatus.Counterexample) confirmed++;
            if (result.Verdicts.Any(v => v.Explanation.Contains("ponovljena već"))) repeated++;

            var verifier = new Verifier(new TestDatabaseFactory(db, catalog), new Oracle(new SqlFrontend().Parse(sql), catalog),
                                        catalog, databases: 120, seed: seed * 1000 + total);
            if (result.Status == CompileStatus.Safe)
            {
                var check = verifier.Check(sql);
                Assert.True(check.Status == VerificationStatus.Pass,
                    $"Safe, a pogrešno:\n{sql}\n{check.Counterexample?.Data}\n{check.Counterexample?.Expected} / {check.Counterexample?.Actual} {check.Error}");
            }
            foreach (var candidate in result.Candidates)
            {
                candidates++;
                var check = verifier.Check(candidate.Candidate.Sql);
                Assert.True(check.Status == VerificationStatus.Pass,
                    $"Kandidat '{candidate.Candidate.Strategy}' pogrešan:\n{sql}\n---\n{candidate.Candidate.Sql}\n" +
                    $"{check.Counterexample?.Data}\n{check.Counterexample?.Expected} / {check.Counterexample?.Actual} {check.Error}");
            }
            CheckKeys(db, catalog, sql, seed * 77 + total);
        }
        return string.Join(", ", counts.Select(c => $"{c.Key} {c.Value}")) +
               $"; potvrđeno {confirmed}, kandidata {candidates}, ponovljeno u bloku {repeated}, preskočeno {skipped}";
    }

    /// Izvedeni ključevi se proveravaju i direktno: u rezultatu bloka ne sme biti dva reda sa istim ključem.
    private static void CheckKeys(SqliteConnection db, SchemaCatalog catalog, string sql, int seed)
    {
        var blocks = QueryAnalyzer.Analyze(new SqlFrontend().Parse(sql), catalog);
        var factory = new TestDatabaseFactory(db, catalog);
        var random = new Random(seed);
        for (var i = 0; i < 25; i++)
        {
            using var test = factory.CreateRandom(random);
            for (var b = 0; b < blocks.Count - 1; b++)
            {
                var output = blocks[b].Output!;
                var upToHere = GrainCompiler.Core.Rewrite.QueryComposer.Compose(blocks.Take(b + 1).ToList(),
                    x => GrainCompiler.Core.Codegen.SqlWriter.Query(x.Plan), forCheck: true);
                foreach (var key in output.Keys)
                {
                    var rows = ResultSet.Run(test, $"SELECT * FROM ({upToHere})").Rows;
                    var at = key.Columns.Select(k => output.Columns.ToList().FindIndex(c => c.Name == k)).ToList();
                    var distinct = rows.Select(r => string.Join("|", at.Select(x => ResultSet.Canon(r[x])))).Distinct().Count();
                    Assert.True(distinct == rows.Count, $"Pogrešan ključ {{{string.Join(",", key.Columns)}}} bloka {output.Name}:\n{sql}");
                }
            }
        }
    }

    private static string RandomQuery(Random random)
    {
        // Ime izvora → njegove brojčane kolone. Blokovi se dodaju u isti rečnik čim se naprave.
        var sources = new Dictionary<string, string[]>
        {
            ["customer"] = ["id", "region_id"], ["orders"] = ["id", "customer_id", "amount"],
            ["payments"] = ["id", "customer_id", "amount"], ["items"] = ["order_id", "product_id", "qty"],
            ["profile"] = ["id", "customer_id", "points"], ["loose"] = ["k", "v"]
        };
        var ctes = new List<string>();
        var inline = new Dictionary<string, string>();   // blokovi koji se pišu kao podupit umesto kao WITH

        for (var b = random.Next(1, 3); b > 0; b--)
        {
            var (sql, columns) = Block(random, sources, inline, isMain: false);
            var name = $"b{sources.Count}";
            if (random.Next(2) == 0) inline[name] = sql; else ctes.Add($"{name} AS ({sql})");
            sources[name] = columns;
        }
        var main = Block(random, sources, inline, isMain: true).Sql;
        // WITH deo sme da pominje samo ranije WITH delove, a podupit se ugrađuje na mestu upotrebe, pa redosled važi.
        return (ctes.Count > 0 ? "WITH " + string.Join(", ", ctes) + " " : "") + main;
    }

    private static (string Sql, string[] Columns) Block(Random random, Dictionary<string, string[]> sources,
                                                        Dictionary<string, string> inline, bool isMain)
    {
        var names = sources.Keys.ToArray();
        string Pick() => random.Next(2) == 0 ? names[random.Next(Math.Max(0, names.Length - 2), names.Length)] : names[random.Next(names.Length)];
        string Source(string name, int i) => inline.TryGetValue(name, out var sql) ? $"({sql}) t{i}" : $"{name} t{i}";

        var tables = new List<string> { Pick() };
        var from = Source(tables[0], 0);
        string Col(int i) => $"t{i}.{sources[tables[i]][random.Next(sources[tables[i]].Length)]}";
        for (var i = 1; i <= random.Next(0, 3); i++)
        {
            tables.Add(Pick());
            from += $" {(random.Next(4) == 0 ? "LEFT JOIN" : "JOIN")} {Source(tables[i], i)} ON {Col(i)} = {Col(random.Next(i))}";
            if (random.Next(4) == 0) from += $" AND {Col(i)} = {random.Next(1, 4)}";
        }
        var tail = random.Next(4) == 0 ? $" WHERE {Col(random.Next(tables.Count))} = {random.Next(1, 4)}" : "";

        var keys = Enumerable.Range(0, random.Next(isMain ? 0 : 1, 4)).Select(_ => Col(random.Next(tables.Count))).Distinct().ToList();
        var shape = isMain ? 0 : random.Next(4);   // 0, 1 = grupisan blok; 2 = DISTINCT; 3 = običan spoj

        var items = keys.ToList();
        if (shape <= 1)
        {
            string[] functions = ["SUM", "SUM", "COUNT", "AVG", "MAX"];
            for (var a = random.Next(1, 3); a > 0; a--)
                items.Add($"{functions[random.Next(functions.Length)]}({Col(random.Next(tables.Count))})");
            if (keys.Count > 0) tail += " GROUP BY " + string.Join(", ", keys);
        }
        var columns = items.Select((_, i) => $"c{i}").ToArray();
        var select = string.Join(", ", items.Select((x, i) => $"{x} AS c{i}"));
        return ($"SELECT {(shape == 2 ? "DISTINCT " : "")}{select} FROM {from}{tail}", columns);
    }
}

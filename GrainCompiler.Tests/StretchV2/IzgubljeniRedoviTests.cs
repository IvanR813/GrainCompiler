using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Explain;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.StretchV2;

// Stavka 6: redovi koje INNER JOIN tiho izbacuje. Uvek napomena, nikad greška.
public class IzgubljeniRedoviTests
{
    private const string Schema = """
        CREATE TABLE region   (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL, region_id INTEGER REFERENCES region(id));
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL REFERENCES orders(id), amount INTEGER NOT NULL, method TEXT NOT NULL);
        """;

    private const string Data = """
        INSERT INTO region VALUES (1, 'Sever'), (2, 'Jug');
        INSERT INTO customer VALUES (1, 'Ana', 1), (2, 'Marko', NULL), (3, 'Jelena', 1);
        INSERT INTO orders VALUES (1, 1, 100), (2, 1, 200), (3, 2, 50);
        INSERT INTO payments VALUES (1, 1, 100, 'kes');
        """;

    private static SqliteConnection Open(string sql)
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
        return db;
    }

    private static CompileResult Compile(string sql)
    {
        using var db = Open(Schema + Data);
        return new GrainCompilerPipeline(new PipelineOptions { Databases = 30 }).Compile(db, sql);
    }

    private static string Notes(string sql) =>
        string.Join("; ", Compile(sql).LossNotes.Select(n => $"{n.Table} {n.Lost}/{n.Total} [{string.Join(",", n.Because)}]"));

    [Theory]
    // Svaka porudžbina ima kupca (NOT NULL strani ključ), ali svaki kupac nema porudžbinu: Jelena nestaje.
    [InlineData("SELECT c.name, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.name", "c 1/3 [o]")]
    [InlineData("SELECT SUM(o.amount) FROM orders o JOIN customer c ON c.id = o.customer_id", "")]
    [InlineData("SELECT c.name, SUM(o.amount) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id GROUP BY c.name", "")]
    // Dva koraka po stranim ključevima; drugi je nullable, pa Marko i njegova porudžbina nestaju.
    [InlineData("SELECT SUM(o.amount) FROM orders o JOIN customer c ON c.id = o.customer_id JOIN region r ON r.id = c.region_id", "o 1/3 [r]")]
    // Dodatni uslov u ON delu izbacuje i red koji ima para.
    [InlineData("SELECT SUM(p.amount) FROM payments p JOIN orders o ON o.id = p.order_id AND o.amount > 100", "p 1/1 [o]")]
    // WHERE nad drugom tabelom je namerno izbacivanje i ne broji se; WHERE nad samom tabelom smanjuje ukupan broj.
    [InlineData("SELECT SUM(o.amount) FROM orders o JOIN customer c ON c.id = o.customer_id WHERE c.name = 'Ana'", "")]
    [InlineData("SELECT SUM(o.amount) FROM orders o JOIN payments p ON p.order_id = o.id WHERE o.customer_id = 1", "o 1/2 [p]")]
    // Preko rezultata bloka.
    [InlineData("WITH t AS (SELECT customer_id, SUM(amount) AS s FROM orders GROUP BY customer_id) SELECT c.name, SUM(t.s) FROM customer c JOIN t ON t.customer_id = c.id GROUP BY c.name", "c 1/3 [t]")]
    public void LostRows(string sql, string expected) => Assert.Equal(expected, Notes(sql));

    [Fact]
    public void Note_DoesNotChangeStatusOrExitCode_AndShowsExample()
    {
        var result = Compile("SELECT c.name, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.name");
        Assert.Equal(CompileStatus.Safe, result.Status);
        Assert.Equal(0, result.ExitCode(CompileMode.Reject));
        Assert.Contains("name = Jelena", ExplainFormatter.Format(result));
    }

    /// Ako alat NE prijavi tabelu, na bazi koja poštuje strane ključeve nijedan njen red ne sme da nestane.
    [Fact]
    public void Silence_IsSound_OnRandomDatabasesWithValidForeignKeys()
    {
        using var schema = Open(Schema);
        var catalog = SchemaCatalog.FromSqlite(schema);
        var factory = new TestDatabaseFactory(schema, catalog);
        var pipeline = new GrainCompilerPipeline(new PipelineOptions { Databases = 1 });
        var random = new Random(11);
        string[] steps =
        [
            "JOIN customer c ON c.id = o.customer_id", "LEFT JOIN customer c ON c.id = o.customer_id",
            "JOIN customer c ON c.id = o.customer_id JOIN region r ON r.id = c.region_id",
            "JOIN customer c ON c.id = o.customer_id LEFT JOIN region r ON r.id = c.region_id",
            "JOIN payments p ON p.order_id = o.id", "JOIN customer c ON c.id = o.customer_id AND c.region_id = 1",
            "JOIN customer c ON c.id = o.customer_id JOIN orders o2 ON o2.customer_id = c.id",
            "JOIN customer c ON c.id = o.id"
        ];
        int silent = 0, lostSomewhere = 0;
        foreach (var step in steps)
        {
            var sql = $"SELECT SUM(o.amount) FROM orders o {step}";
            var reported = pipeline.Compile(schema, sql).LossNotes.Any(n => n.Table == "o");
            var lost = false;
            for (var i = 0; i < 150; i++)
            {
                using var db = factory.CreateRandom(random);
                RemoveOrphans(db);
                lost |= (long)ResultSet.Run(db, $"SELECT COUNT(*) FROM orders WHERE id NOT IN (SELECT o.id FROM orders o {step})").Rows[0][0]! > 0;
            }
            if (!reported) silent++;
            if (lost) lostSomewhere++;
            Assert.True(reported || !lost, "Prećutan gubitak: " + sql);
        }
        // "o JOIN c JOIN o2 preko c" ne gubi ništa (o2 = o), ali naš dokaz to ne vidi: prijava viška je dozvoljena.
        Assert.Equal((3, 4), (silent, lostSomewhere));
    }

    private static void RemoveOrphans(SqliteConnection db)
    {
        while (true)
        {
            var orphans = ResultSet.Run(db, "PRAGMA foreign_key_check").Rows;
            if (orphans.Count == 0) return;
            foreach (var row in orphans) ResultSet.Run(db, $"DELETE FROM \"{row[0]}\" WHERE rowid = {row[1]}");
        }
    }
}

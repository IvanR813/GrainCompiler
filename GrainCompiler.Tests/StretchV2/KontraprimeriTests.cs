using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.StretchV2;

// Stavka 4: baze krojene po upitu. Upiti su takvi da ih potpuno nasumična baza praktično nikad ne pogodi.
public class KontraprimeriTests
{
    private const string Schema = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL, country TEXT NOT NULL);
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, amount INTEGER NOT NULL, status TEXT NOT NULL, day TEXT NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL, amount INTEGER NOT NULL);
        CREATE TABLE items    (order_id INTEGER NOT NULL, line INTEGER NOT NULL, qty INTEGER NOT NULL, PRIMARY KEY (order_id, line));
        """;

    private static CompileResult Compile(string sql, int databases = 200)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using (var cmd = db.CreateCommand()) { cmd.CommandText = Schema; cmd.ExecuteNonQuery(); }
        return new GrainCompilerPipeline(new PipelineOptions { Databases = databases }).Compile(db, sql);
    }

    [Theory]
    // tekst i veliki broj u uslovima
    [InlineData("SELECT c.id, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.order_id = o.id WHERE o.status = 'placeno' AND o.amount > 5000 GROUP BY c.id")]
    // četiri tabele i tri uslova
    [InlineData("SELECT c.country, SUM(p.amount) FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.order_id = o.id JOIN items i ON i.order_id = o.id WHERE c.country = 'Srbija' AND o.day >= '2026-01-01' AND i.qty > 40 GROUP BY c.country")]
    // fan-out preko rezultata bloka
    [InlineData("WITH t AS (SELECT order_id, line, SUM(qty) AS q FROM items WHERE qty > 700 GROUP BY order_id, line) SELECT SUM(o.amount) FROM orders o JOIN t ON t.order_id = o.id WHERE o.status LIKE 'pla%'")]
    public void SelectiveConditions_StillGetCounterexample(string sql)
    {
        var result = Compile(sql);
        Assert.Equal(CompileStatus.Hazard, result.Status);
        Assert.Equal(VerificationStatus.Counterexample, result.OriginalCheck!.Status);
        Assert.Equal(VerificationStatus.Pass, result.Chosen!.Outcome.Status);
    }

    [Fact]
    public void ImpossibleConditions_AreReportedAsUnconfirmed()
    {
        var result = Compile("SELECT SUM(o.amount) FROM orders o JOIN payments p ON p.order_id = o.id WHERE o.id > 5 AND o.id < 5");
        Assert.Equal(CompileStatus.Hazard, result.Status);
        Assert.Equal(VerificationStatus.Pass, result.OriginalCheck!.Status);
        Assert.Contains("KONTRAPRIMER NIJE NAĐEN", GrainCompiler.Core.Explain.ExplainFormatter.Format(result));
    }

    [Theory]
    [InlineData("SELECT o.id, AVG(o.amount) FROM orders o JOIN payments p ON p.order_id = o.id GROUP BY o.id", CompileStatus.Safe)]
    [InlineData("SELECT o.id, SUM(o.amount) FROM orders o JOIN payments p ON p.order_id = o.id GROUP BY o.id", CompileStatus.Hazard)]
    [InlineData("SELECT o.customer_id, AVG(o.amount) FROM orders o JOIN payments p ON p.order_id = o.id GROUP BY o.customer_id", CompileStatus.Hazard)]
    public void AverageOfOneValue_IsNotAlarm(string sql, CompileStatus expected) => Assert.Equal(expected, Compile(sql, 60).Status);
}

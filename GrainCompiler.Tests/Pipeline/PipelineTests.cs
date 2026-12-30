using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.Pipeline;

public class PipelineTests
{
    private const string Schema = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL, credit_limit INTEGER NOT NULL);
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
        CREATE TABLE items    (order_id INTEGER NOT NULL REFERENCES orders(id), product_id INTEGER NOT NULL, qty INTEGER NOT NULL,
                               PRIMARY KEY (order_id, product_id));
        """;

    private static CompileResult Compile(string sql)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using (var cmd = db.CreateCommand()) { cmd.CommandText = Schema; cmd.ExecuteNonQuery(); }
        return new GrainCompilerPipeline(new PipelineOptions { Databases = 100 }).Compile(db, sql);
    }

    [Fact]
    public void FanOut_BothCandidatesPass_PreAggregationIsChosen_OriginalHasCounterexample()
    {
        var result = Compile("""
            SELECT c.id, SUM(o.amount), SUM(p.amount)
            FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id
            GROUP BY c.id
            """);

        Assert.Equal(CompileStatus.Hazard, result.Status);
        Assert.Equal(VerificationStatus.Counterexample, result.OriginalCheck!.Status);
        Assert.Equal(2, result.Candidates.Count);
        Assert.All(result.Candidates, c => Assert.Equal(VerificationStatus.Pass, c.Outcome.Status));
        Assert.Equal("pre-agregacija", result.Chosen!.Candidate.Strategy);
        Assert.Equal(0, result.ExitCode(CompileMode.Repair));
        Assert.Equal(1, result.ExitCode(CompileMode.Explain));
        Assert.Equal(2, result.ExitCode(CompileMode.Reject));
    }

    // Lanac orders → items nije zvezda oko customer, pa pre-agregacija ne važi; ostaje izbacivanje duplikata.
    [Fact]
    public void Chain_PreAggregationNotApplicable_DedupIsChosen()
    {
        var result = Compile("""
            SELECT c.id, SUM(o.amount)
            FROM customer c JOIN orders o ON o.customer_id = c.id JOIN items i ON i.order_id = o.id
            GROUP BY c.id
            """);

        Assert.Equal(CompileStatus.Hazard, result.Status);
        // S3: items ne daje meru ni ključ grupe, pa EXISTS popravka postaje prva i najčitljivija.
        Assert.Equal("EXISTS umesto spoja", result.Chosen!.Candidate.Strategy);
        Assert.Contains("EXISTS (SELECT 1 FROM items AS i WHERE i.order_id = o.id)", result.Chosen.Candidate.Sql);
        Assert.All(result.Candidates, c => Assert.Equal(VerificationStatus.Pass, c.Outcome.Status));
    }

    [Theory]
    [InlineData("SELECT c.id, SUM(o.amount), SUM(p.amount) FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id WHERE p.id = 7 GROUP BY c.id", CompileStatus.Hazard)]
    [InlineData("SELECT c.id, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id WHERE p.id = 7 GROUP BY c.id", CompileStatus.Safe)]
    [InlineData("SELECT c.id, COUNT(*) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id", CompileStatus.Safe)]
    [InlineData("SELECT c.id, COUNT(*) FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id GROUP BY c.id", CompileStatus.Unknown)]
    [InlineData("SELECT c.id, COUNT(*) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id GROUP BY c.id", CompileStatus.Unknown)]
    [InlineData("SELECT c.id, SUM(o.amount) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id GROUP BY c.id", CompileStatus.Safe)]
    [InlineData("SELECT c.name, SUM(c.credit_limit) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id GROUP BY c.name", CompileStatus.Hazard)]
    [InlineData("SELECT c.id, SUM(o.amount) FROM customer c RIGHT JOIN orders o ON o.customer_id = c.id GROUP BY c.id", CompileStatus.Unsupported)]
    [InlineData("SELECT o.id, SUM(i.qty * o.amount) FROM orders o JOIN items i ON i.order_id = o.id GROUP BY o.id", CompileStatus.Safe)]
    [InlineData("SELECT c.id, SUM(i.qty * o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id JOIN items i ON i.order_id = o.id JOIN payments p ON p.customer_id = c.id GROUP BY c.id", CompileStatus.Hazard)]
    [InlineData("SELECT c.id, SUM(o.nema) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id", CompileStatus.Invalid)]
    [InlineData("SELECT c.id, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id ORDER BY c.id", CompileStatus.Safe)]
    public void Status(string sql, CompileStatus expected) =>
        Assert.Equal(expected, Compile(sql).Status);
}

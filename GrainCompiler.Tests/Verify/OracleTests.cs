using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Verify;
using GrainCompiler.Tests.Fixtures;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Verify;

public class OracleTests
{
    private const string FanOut = """
        SELECT c.id, SUM(o.amount), SUM(p.amount)
        FROM customer c
        JOIN orders o ON o.customer_id = c.id
        JOIN payments p ON p.customer_id = c.id
        GROUP BY c.id
        """;

    private static Oracle OracleFor(string sql, Microsoft.Data.Sqlite.SqliteConnection db) =>
        new(new SqlFrontend().Parse(sql), BuildPlan(sql), SchemaCatalog.FromSqlite(db));

    // "Gotovo kad" Koraka 5.
    [Fact]
    public void FanOutExample_OracleSays300And60_QuerySays900And120()
    {
        using var db = SchemaFixture.CreateOpenConnection();
        TestDatabaseFactoryAccess.Run(db, """
            INSERT INTO customer VALUES (1, 'Ana', 1000);
            INSERT INTO orders VALUES (1, 1, 100), (2, 1, 200);
            INSERT INTO payments VALUES (7, 1, 10), (8, 1, 20), (9, 1, 30);
            """);

        var expected = OracleFor(FanOut, db).Expected(db);
        var actual = ResultSet.Run(db, FanOut);

        Assert.Equal("(1 | 300 | 60)", expected.ToString());
        Assert.Equal("(1 | 900 | 120)", actual.ToString());
        Assert.False(expected.SameAs(actual));
    }

    [Fact]
    public void NoGroupBy_AlwaysOneRow_EvenWithoutData()
    {
        using var db = SchemaFixture.CreateOpenConnection();
        const string sql = "SELECT SUM(o.amount), COUNT(o.id) FROM orders o";

        Assert.Equal("(NULL | 0)", OracleFor(sql, db).Expected(db).ToString());
        Assert.Equal("(NULL | 0)", ResultSet.Run(db, sql).ToString());
    }

    [Fact]
    public void Verifier_FindsAndShrinksCounterexampleForNaiveQuery()
    {
        using var db = SchemaFixture.CreateOpenConnection();
        var catalog = SchemaCatalog.FromSqlite(db);
        var verifier = new Verifier(new TestDatabaseFactory(db, catalog), OracleFor(FanOut, db), catalog);

        var outcome = verifier.Check(FanOut);

        Assert.Equal(VerificationStatus.Counterexample, outcome.Status);
        // Najmanja baza koja pokazuje problem: jedan kupac, jedna porudžbina, dve uplate (ili obrnuto).
        var rows = outcome.Counterexample.Data.Split('(').Length - 1;
        Assert.Equal(4, rows);
    }
}

internal static class TestDatabaseFactoryAccess
{
    public static void Run(Microsoft.Data.Sqlite.SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

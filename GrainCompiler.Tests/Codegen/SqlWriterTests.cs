using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Verify;
using GrainCompiler.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Codegen;

public class SqlWriterTests
{
    private const string Data = """
        INSERT INTO customer VALUES (1, 'Ana', 1000), (2, 'Ana', 500), (3, 'Ceca', 300);
        INSERT INTO orders VALUES (1, 1, 100), (2, 1, 200), (3, 2, 50), (4, 3, 70);
        INSERT INTO payments VALUES (1, 1, 10), (2, 1, 20), (3, 1, 30), (4, 2, 5);
        """;

    // "Gotovo kad" Koraka 4: original i generisani SQL vraćaju iste redove.
    [Theory]
    [InlineData("SELECT c.id, SUM(o.amount), SUM(p.amount) FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id GROUP BY c.id")]
    [InlineData("SELECT c.name AS ime, COUNT(o.id) AS broj, AVG(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.name")]
    [InlineData("SELECT SUM(o.amount) FROM orders o WHERE o.amount > 60 AND (o.id = 1 OR o.customer_id = 3)")]
    [InlineData("SELECT COUNT(*), COUNT(DISTINCT o.customer_id), MIN(o.amount), MAX(o.amount) FROM orders o")]
    [InlineData("SELECT id, name FROM customer WHERE name = 'Ana'")]
    [InlineData("SELECT \"group\".id FROM customer AS \"group\" WHERE \"group\".id = 1")]
    public void GeneratedSql_ReturnsTheSameRows(string sql)
    {
        using var db = SchemaFixture.CreateOpenConnection();
        using (var cmd = db.CreateCommand()) { cmd.CommandText = Data; cmd.ExecuteNonQuery(); }

        var generated = SqlWriter.Query(BuildPlan(sql));

        Assert.True(ResultSet.Run(db, sql).SameAs(ResultSet.Run(db, generated)), generated);
    }

    [Fact]
    public void BigIntegerLiteral_IsWrittenExactlyAsTyped()
    {
        var generated = SqlWriter.Query(BuildPlan("SELECT id FROM customer WHERE id = 9007199254740993"));
        Assert.Contains("9007199254740993", generated);
    }
}

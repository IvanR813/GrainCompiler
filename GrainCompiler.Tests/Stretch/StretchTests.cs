using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Explain;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Stretch;

public class StretchTests
{
    private static SqliteConnection Open(string sql)
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
        return db;
    }

    // S2: ključ koji postoji samo u podacima.
    private const string Shops = """
        CREATE TABLE region (code TEXT, budget INTEGER);
        CREATE TABLE shop (id INTEGER PRIMARY KEY, region_code TEXT NOT NULL, revenue INTEGER NOT NULL);
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 30)
        INSERT INTO region SELECT 'R' || i, i FROM n;
        INSERT INTO shop VALUES (1, 'R1', 100), (2, 'R1', 50), (3, 'R2', 70);
        """;

    private const string ShopQuery = "SELECT SUM(s.revenue) FROM shop s JOIN region r ON s.region_code = r.code";

    [Fact]
    public void ObservedKey_TurnsFanOutIntoSafeWithAssumption()
    {
        using var db = Open(Shops);
        var declaredOnly = SchemaCatalog.FromSqlite(db);
        var discovered = KeyDiscovery.Discover(db, declaredOnly);

        var before = Assert.Single(new HazardDetector().Detect(BuildPlan(ShopQuery), declaredOnly));
        var after = Assert.Single(new HazardDetector().Detect(BuildPlan(ShopQuery), discovered));

        Assert.Equal(VerdictKind.FanOut, before.Kind);
        Assert.Equal(VerdictKind.Safe, after.Kind);
        var assumption = Assert.Single(after.Assumptions);
        Assert.Equal(EvidenceLevel.Observed, assumption.Key.Evidence);
        Assert.Equal(["code"], assumption.Key.Columns);
    }

    [Fact]
    public void DeclaredKeyContradictedByData_IsConflict_AndIsNotUsed()
    {
        using var db = Open(Shops + "INSERT INTO region VALUES ('R1', 99);");
        var declared = new Dictionary<string, IReadOnlyList<string[]>> { ["region"] = [["code"]] };
        var catalog = KeyDiscovery.Discover(db, SchemaCatalog.FromSqlite(db), declared);

        Assert.Contains(catalog.Tables["region"].Keys, k => k.Evidence == EvidenceLevel.Conflict);
        Assert.Equal(VerdictKind.FanOut, Assert.Single(new HazardDetector().Detect(BuildPlan(ShopQuery), catalog)).Kind);
    }

    // S1 i S6 sa konkretnim brojevima.
    [Fact]
    public void ProductMeasure_And_LeftJoin_GiveExpectedNumbers()
    {
        using var db = Open("""
            CREATE TABLE orders (id INTEGER PRIMARY KEY, amount INTEGER NOT NULL);
            CREATE TABLE items (order_id INTEGER NOT NULL, product_id INTEGER NOT NULL, qty INTEGER NOT NULL, PRIMARY KEY (order_id, product_id));
            CREATE TABLE notes (id INTEGER PRIMARY KEY, order_id INTEGER, text TEXT);
            INSERT INTO orders VALUES (1, 100), (2, 50);
            INSERT INTO items VALUES (1, 1, 2), (1, 2, 3);
            INSERT INTO notes VALUES (1, 1, 'a'), (2, 1, 'b');
            """);
        const string sql = """
            SELECT o.id, SUM(i.qty * o.amount), SUM(o.amount)
            FROM orders o LEFT JOIN items i ON i.order_id = o.id LEFT JOIN notes n ON n.order_id = o.id
            GROUP BY o.id
            """;

        var result = new GrainCompilerPipeline().Compile(db, sql);

        Assert.Equal(CompileStatus.Hazard, result.Status);
        Assert.Equal("(1 | 1000 | 400) (2 | NULL | 50)", ResultSet.Run(db, sql).ToString());   // dupliran
        Assert.Equal("(1 | 500 | 100) (2 | NULL | 50)", ResultSet.Run(db, result.Chosen!.Candidate.Sql).ToString());
    }

    // S4 i S10.
    [Fact]
    public void CostModel_PicksAPassingCandidate_AndJsonReportHasVerdicts()
    {
        using var db = Open("""
            CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, amount INTEGER NOT NULL);
            CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, amount INTEGER NOT NULL);
            """);
        var result = new GrainCompilerPipeline().Compile(db,
            "SELECT c.id, SUM(o.amount), SUM(p.amount) FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id GROUP BY c.id");

        var choice = CostModel.Choose(db, result.Candidates);
        Assert.NotNull(choice);
        Assert.Equal(VerificationStatus.Pass, choice!.Candidate.Outcome.Status);

        var json = JsonReport.Write(result, CompileMode.Explain);
        Assert.Contains("\"status\": \"Hazard\"", json);
        Assert.Contains("\"kind\": \"FanOut\"", json);
    }
}

using System.Text.Json;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Explain;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.StretchV2;

// Stavka 1: ključevi iz podataka, izbor po ceni i JSON rade kroz pipeline, a ne samo zasebno.
public class PovezivanjeTests
{
    private const string Shops = """
        CREATE TABLE region (code TEXT NOT NULL, budget INTEGER NOT NULL);
        CREATE TABLE shop (id INTEGER PRIMARY KEY, region_code TEXT NOT NULL, revenue INTEGER NOT NULL);
        CREATE TABLE visit (id INTEGER PRIMARY KEY, shop_id INTEGER NOT NULL, people INTEGER NOT NULL);
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 30)
        INSERT INTO region SELECT 'R' || i, i FROM n;
        INSERT INTO shop VALUES (1, 'R1', 100), (2, 'R1', 50), (3, 'R2', 70);
        INSERT INTO visit VALUES (1, 1, 5), (2, 1, 6);
        """;

    private const string JoinRegion = "SELECT SUM(s.revenue) FROM shop s JOIN region r ON s.region_code = r.code";

    private static SqliteConnection Open(string extra = "")
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = Shops + extra;
        cmd.ExecuteNonQuery();
        return db;
    }

    private static CompileResult Compile(SqliteConnection db, string sql, PipelineOptions? options = null) =>
        new GrainCompilerPipeline(options ?? new PipelineOptions { Databases = 60 }).Compile(db, sql);

    private static Dictionary<string, IReadOnlyList<string[]>> CodeIsKey => new() { ["region"] = [["code"]] };

    [Fact]
    public void WithoutDiscovery_Hazard_WithDiscovery_SafeButNotForReject()
    {
        using var db = Open();

        Assert.Equal(CompileStatus.Hazard, Compile(db, JoinRegion).Status);

        var discovered = Compile(db, JoinRegion, new PipelineOptions { DiscoverKeys = true });
        Assert.Equal(CompileStatus.Safe, discovered.Status);
        Assert.Equal(0, discovered.ExitCode(CompileMode.Explain));
        Assert.Equal(2, discovered.ExitCode(CompileMode.Reject));   // viđeno u podacima nije dokaz
        Assert.Contains("PRETPOSTAVKA [Observed]", ExplainFormatter.Format(discovered));
    }

    [Fact]
    public void DeclaredKey_IsAcceptedByReject_UnlessDataContradictsIt()
    {
        using var good = Open();
        var accepted = Compile(good, JoinRegion, new PipelineOptions { DeclaredKeys = CodeIsKey });
        Assert.Equal(CompileStatus.Safe, accepted.Status);
        Assert.Equal(0, accepted.ExitCode(CompileMode.Reject));

        using var bad = Open("INSERT INTO region VALUES ('R1', 99);");
        Assert.Equal(CompileStatus.Hazard, Compile(bad, JoinRegion, new PipelineOptions { DeclaredKeys = CodeIsKey }).Status);
    }

    [Fact]
    public void DeclaredKey_WithTypo_FailsLoudly()
    {
        using var db = Open();
        var typo = new Dictionary<string, IReadOnlyList<string[]>> { ["region"] = [["cod"]] };

        var result = Compile(db, JoinRegion, new PipelineOptions { DeclaredKeys = typo });

        Assert.Equal(CompileStatus.Unsupported, result.Status);
        Assert.Contains("nema kolonu 'cod'", result.Error);
    }

    // Presuda sme da zavisi od pretpostavke, popravka ne sme. Zato je proveravamo na bazama u kojima
    // pretpostavka NE važi (katalog bez otkrivenih ključeva, pa region.code sme da se ponavlja).
    [Fact]
    public void RepairStaysCorrect_EvenWhenAssumptionIsBroken()
    {
        const string sql = """
            SELECT r.code, SUM(s.revenue), SUM(v.people)
            FROM shop s JOIN region r ON s.region_code = r.code JOIN visit v ON v.shop_id = s.id
            GROUP BY r.code
            """;
        using var db = Open();
        var result = Compile(db, sql, new PipelineOptions { DiscoverKeys = true, Databases = 60 });
        Assert.Equal(CompileStatus.Hazard, result.Status);
        Assert.True(result.ReliesOnObservedKey);

        var plainCatalog = SchemaCatalog.FromSqlite(db);
        var statement = new SqlFrontend().Parse(sql);
        var oracle = new Oracle(statement, plainCatalog);
        var verifier = new Verifier(new TestDatabaseFactory(db, plainCatalog), oracle, plainCatalog, databases: 300, seed: 5);

        Assert.NotEmpty(result.Candidates);
        Assert.All(result.Candidates, c => Assert.Equal(VerificationStatus.Pass, verifier.Check(c.Candidate.Sql).Status));
    }

    // Ispravka prethodnog stretch koda: mera iz desne tabele LEFT JOIN-a je bila lažna uzbuna.
    [Theory]
    [InlineData("SELECT s.region_code, SUM(v.people) FROM shop s LEFT JOIN visit v ON v.shop_id = s.id GROUP BY s.region_code", CompileStatus.Safe)]
    [InlineData("SELECT SUM(v.people) FROM shop s LEFT JOIN visit v ON v.shop_id = s.id", CompileStatus.Safe)]
    [InlineData("SELECT SUM(s.revenue) FROM shop s LEFT JOIN visit v ON v.shop_id = s.id", CompileStatus.Hazard)]
    [InlineData("SELECT SUM(s.revenue) FROM shop s LEFT JOIN visit v ON v.shop_id = s.id WHERE v.id = 1", CompileStatus.Safe)]
    [InlineData("SELECT SUM(v.people) FROM shop s LEFT JOIN visit v ON v.shop_id = s.id LEFT JOIN visit w ON w.shop_id = s.id", CompileStatus.Hazard)]
    public void LeftJoin_Precision(string sql, CompileStatus expected)
    {
        using var db = Open();
        Assert.Equal(expected, Compile(db, sql).Status);
    }

    [Fact]
    public void ChooseByCost_PicksCheapestPassingCandidate_AndJsonIsValid()
    {
        const string sql = """
            SELECT s.id, SUM(s.revenue) FROM shop s JOIN visit v ON v.shop_id = s.id GROUP BY s.id
            """;
        using var db = Open();
        var result = Compile(db, sql, new PipelineOptions { ChooseByCost = true, Databases = 60 });

        Assert.NotNull(result.Cost);
        Assert.Same(result.Cost!.Candidate, result.Chosen);
        var chosenCost = result.Cost.Costs.Single(c => c.Strategy == result.Chosen!.Candidate.Strategy).Cost;
        Assert.All(result.Cost.Costs, c => Assert.True(chosenCost <= c.Cost));

        using var json = JsonDocument.Parse(JsonReport.Write(result, CompileMode.Repair));
        Assert.Equal("Hazard", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(result.Chosen!.Candidate.Sql, json.RootElement.GetProperty("chosenSql").GetString());
        Assert.True(json.RootElement.GetProperty("cost").GetProperty("costs").GetArrayLength() >= 2);
    }
}

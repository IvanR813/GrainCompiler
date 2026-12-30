using GrainCompiler.Core.Explain;
using GrainCompiler.Core.Pipeline;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.StretchV2;

// Stavka 5: da li je fan-out stvaran, ili u šemi samo nedostaje ključ.
public class PredlogKljucaTests
{
    // 30 regiona sa jedinstvenom šifrom koja nije deklarisana, prodavnice, i kurs po (valuta, dan).
    private const string Data = """
        CREATE TABLE region (code TEXT NOT NULL, name TEXT NOT NULL);
        CREATE TABLE shop   (id INTEGER PRIMARY KEY, region_code TEXT NOT NULL, revenue INTEGER NOT NULL);
        CREATE TABLE visit  (id INTEGER PRIMARY KEY, shop_id INTEGER NOT NULL);
        CREATE TABLE rate   (currency TEXT NOT NULL, day INTEGER NOT NULL, value REAL NOT NULL);
        CREATE TABLE sale   (id INTEGER PRIMARY KEY, currency TEXT NOT NULL, day INTEGER NOT NULL, amount INTEGER NOT NULL);
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 30)
        INSERT INTO region SELECT 'R' || i, 'region ' || (i % 5) FROM n;
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 30)
        INSERT INTO rate SELECT CASE WHEN i % 2 = 0 THEN 'EUR' ELSE 'USD' END, i / 2, 1.5 FROM n;
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 30)
        INSERT INTO visit SELECT i, i % 7 FROM n;
        INSERT INTO shop VALUES (1, 'R1', 100), (2, 'R2', 50);
        """;

    private static CompileResult Compile(string sql, string extra = "")
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using (var cmd = db.CreateCommand()) { cmd.CommandText = Data + extra; cmd.ExecuteNonQuery(); }
        return new GrainCompilerPipeline(new PipelineOptions { Databases = 40 }).Compile(db, sql);
    }

    private const string ByRegion = "SELECT r.name, SUM(s.revenue) FROM shop s JOIN region r ON s.region_code = r.code GROUP BY r.name";

    [Fact]
    public void MissingKey_IsSuggested_AndFixesTheVerdict()
    {
        var result = Compile(ByRegion);
        Assert.Equal(CompileStatus.Hazard, result.Status);

        var suggestion = Assert.Single(result.KeySuggestions);
        Assert.Equal(KeySupport.Holds, suggestion.Support);
        Assert.Equal(["code"], suggestion.Columns);   // poznato je i name (ključ grupe), ali je dovoljan uži ključ
        Assert.Contains("CREATE UNIQUE INDEX", ExplainFormatter.Format(result));

        // Ako se predlog izvrši, isti upit je dokazano bezbedan.
        Assert.Equal(CompileStatus.Safe, Compile(ByRegion, suggestion.CreateIndexSql!).Status);
    }

    [Fact]
    public void CompositeKey_IsSuggestedAsAWhole()
    {
        var suggestion = Assert.Single(Compile("SELECT SUM(s.amount) FROM sale s JOIN rate r ON r.currency = s.currency AND r.day = s.day").KeySuggestions);
        Assert.Equal((KeySupport.Holds, "currency,day"), (suggestion.Support, string.Join(",", suggestion.Columns)));
    }

    [Fact]
    public void RealFanOut_ShowsTheRepeatedValue()
    {
        var suggestion = Assert.Single(Compile("SELECT SUM(s.revenue) FROM shop s JOIN visit v ON v.shop_id = s.id").KeySuggestions);
        Assert.Equal(KeySupport.Contradicted, suggestion.Support);
        Assert.Contains("postoji u 5 redova", suggestion.Evidence);
        Assert.Null(suggestion.CreateIndexSql);
    }

    [Fact]
    public void FewRows_SaysNothing() =>
        Assert.Equal(KeySupport.TooFewRows,
            Assert.Single(Compile("SELECT SUM(r.day) FROM rate r JOIN shop s ON s.region_code = r.currency").KeySuggestions).Support);

    [Fact]
    public void IntermediateResult_AsksForGroupBy()
    {
        var suggestion = Assert.Single(Compile(
            "WITH t AS (SELECT shop_id, id, COUNT(*) AS n FROM visit GROUP BY shop_id, id) SELECT SUM(s.revenue) FROM shop s JOIN t ON t.shop_id = s.id").KeySuggestions);
        Assert.Equal(KeySupport.IntermediateResult, suggestion.Support);
    }

    [Fact]
    public void UnconnectedTable_HasNoSuggestion() =>
        Assert.Empty(Compile("SELECT SUM(s.revenue) FROM shop s JOIN visit v ON v.id > s.id").KeySuggestions);
}

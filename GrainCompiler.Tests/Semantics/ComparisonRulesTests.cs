using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Semantics;

// P13-P15: "=" u SQLite-u ne znači uvek "ista vrednost", a PRIMARY KEY ne znači uvek NOT NULL.
public class ComparisonRulesTests
{
    private const string Schema = """
        CREATE TABLE ev (id INTEGER PRIMARY KEY, v REAL NOT NULL);
        CREATE TABLE code_bin (code TEXT PRIMARY KEY NOT NULL, w REAL);
        CREATE TABLE use_nocase (id INTEGER PRIMARY KEY, code TEXT COLLATE NOCASE NOT NULL, v REAL NOT NULL);
        CREATE TABLE use_int (id INTEGER PRIMARY KEY, code INTEGER NOT NULL, v REAL NOT NULL);
        CREATE TABLE use_text (id INTEGER PRIMARY KEY, code TEXT NOT NULL, v REAL NOT NULL);
        CREATE TABLE desc_key (id INTEGER PRIMARY KEY DESC, v REAL);
        """;

    private static SqliteConnection Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = Schema;
        cmd.ExecuteNonQuery();
        return connection;
    }

    [Theory]
    [InlineData("SELECT SUM(u.v) FROM use_nocase u JOIN code_bin b ON u.code = b.code", VerdictKind.FanOut)]
    [InlineData("SELECT SUM(u.v) FROM use_int u JOIN code_bin b ON u.code = b.code", VerdictKind.FanOut)]
    // Obrnut smer: tekst određuje tačno jedan broj, pa numerički ključ JESTE određen.
    [InlineData("SELECT SUM(u.v) FROM use_text u JOIN ev e ON e.id = u.code", VerdictKind.Safe)]
    [InlineData("SELECT SUM(e.v) FROM ev e JOIN use_text u ON e.id = u.code", VerdictKind.FanOut)]
    [InlineData("SELECT SUM(u.v) FROM use_text u JOIN code_bin b ON u.code = b.code", VerdictKind.Safe)]
    [InlineData("SELECT d.id, SUM(e.v) FROM ev e JOIN desc_key d ON d.v > e.v GROUP BY d.id", VerdictKind.FanOut)]
    public void EqualityMustMeanTheSameValue(string sql, VerdictKind expected)
    {
        using var connection = Open();
        var verdict = Assert.Single(new HazardDetector().Detect(BuildPlan(sql), SchemaCatalog.FromSqlite(connection)));
        Assert.Equal(expected, verdict.Kind);
    }

    [Theory]
    [InlineData("SELECT SUM(e.nema) FROM ev e")]
    [InlineData("SELECT e.nema, SUM(e.v) FROM ev e GROUP BY e.id")]
    [InlineData("SELECT SUM(e.v) FROM ev e WHERE zzz.abc = 1")]
    [InlineData("SELECT SUM(e.x.v) FROM ev e")]
    public void UnknownColumn_IsRejected(string sql)
    {
        using var connection = Open();
        Assert.Throws<InvalidOperationException>(() => QueryValidator.EnsureValid(connection, sql));
    }
}
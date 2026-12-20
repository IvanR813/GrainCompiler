using System;
using System.Globalization;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Frontend;

// RUNDA 3: problemi 9 (builder deo), 10, 12, 13.
public class RelNodeBuilderRound3Tests
{
    private const string JoinPart = "FROM customer c JOIN orders o ON o.customer_id = c.id";

    // ---- Problem 10: agregat sa aliasom i agregat bez GROUP BY ----

    [Fact]
    public void AggregateWithAlias_IsCollected()
    {
        var plan = BuildPlan($"SELECT c.id, SUM(o.amount) AS total {JoinPart} GROUP BY c.id");

        var project = Assert.IsType<ProjectNode>(plan);
        var aggregate = Assert.IsType<AggregateNode>(project.Input);

        var sum = Assert.Single(aggregate.Aggregates);
        Assert.Equal(AggregateKind.Sum, sum.Kind);
        var argument = Assert.IsType<ColumnRef>(sum.Argument);
        Assert.Equal("o", argument.Table);
        Assert.Equal("amount", argument.Column);

        var projected = Assert.IsType<ColumnRef>(Assert.Single(project.Columns));
        Assert.Equal("id", projected.Column);
    }

    [Fact]
    public void AggregateWithoutGroupBy_BuildsAggregateNodeWithEmptyKeys()
    {
        var plan = BuildPlan($"SELECT SUM(o.amount) {JoinPart}");

        var project = Assert.IsType<ProjectNode>(plan);
        Assert.Empty(project.Columns);

        var aggregate = Assert.IsType<AggregateNode>(project.Input);
        Assert.Empty(aggregate.GroupKeys);
        Assert.Single(aggregate.Aggregates);
        Assert.IsType<JoinNode>(aggregate.Input);
    }

    [Fact]
    public void AggregateWithoutGroupBy_MixedWithPlainColumn_ThrowsNotSupported()
    {
        Assert.Throws<NotSupportedException>(() => BuildPlan($"SELECT c.id, SUM(o.amount) {JoinPart}"));
    }

    // Ranije: funkcija bez GROUP BY-a je tiho preskakana i ProjectNode je ostajao prazan.
    [Fact]
    public void NonAggregateFunction_ThrowsInsteadOfBeingSkipped()
    {
        var ex = Assert.Throws<NotSupportedException>(() => BuildPlan("SELECT UPPER(name) FROM customer"));
        Assert.Contains("UPPER", ex.Message);
    }

    // ---- Problem 12: nepodržane klauze ----

    [Theory]
    [InlineData("SELECT DISTINCT id FROM customer", "DISTINCT")]
    [InlineData("SELECT c.id, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id HAVING SUM(o.amount) > 10", "HAVING")]
    [InlineData("SELECT id FROM customer ORDER BY id", "ORDER BY")]
    [InlineData("SELECT id FROM customer LIMIT 5", "LIMIT")]
    public void UnsupportedClause_ThrowsNotSupported_NamingTheClause(string sql, string clause)
    {
        var ex = Assert.Throws<NotSupportedException>(() => BuildPlan(sql));
        Assert.Contains(clause, ex.Message);
    }

    // ---- Problem 13: decimalni literal ne sme zavisiti od jezika računara ----

    [Fact]
    public void DecimalLiteral_IsParsedIndependentlyOfCurrentCulture()
    {
        // Ručno pravljena kultura (decimalni zarez, tačka kao separator hiljada): radi i kad
        // je uključen InvariantGlobalization, za razliku od new CultureInfo("de-DE").
        var commaCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        commaCulture.NumberFormat.NumberDecimalSeparator = ",";
        commaCulture.NumberFormat.NumberGroupSeparator = ".";

        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = commaCulture;

            var plan = BuildPlan("SELECT id FROM customer WHERE price = 3.14");

            var filter = Assert.IsType<FilterNode>(Assert.IsType<ProjectNode>(plan).Input);
            var comparison = Assert.IsType<Comparison>(filter.Predicate);
            var literal = Assert.IsType<Literal>(comparison.Right);
            Assert.Equal(3.14, Assert.IsType<double>(literal.Value));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // ---- Problem 9 (builder): navodnici i kvalifikovana imena ----

    [Fact]
    public void QuotedTableAndAlias_AreUnquoted_AndKeepTheirCase()
    {
        // Ako ovaj test prođe i PRE popravke, ToString() već skida navodnike — popravka je bezopasna.
        var plan = BuildPlan("SELECT id FROM \"Customer\" AS \"C\"");

        var scan = Assert.IsType<ScanNode>(Assert.IsType<ProjectNode>(plan).Input);
        Assert.Equal("Customer", scan.TableName);
        Assert.Equal("C", scan.Alias);
    }

    [Fact]
    public void QuotedJoinTable_IsUnquoted()
    {
        var plan = BuildPlan("SELECT c.id FROM customer c JOIN \"Orders\" o ON o.customer_id = c.id");

        var join = Assert.IsType<JoinNode>(Assert.IsType<ProjectNode>(plan).Input);
        Assert.Equal("Orders", Assert.IsType<ScanNode>(join.Right).TableName);
    }

    [Fact]
    public void SchemaQualifiedTableName_ThrowsNotSupported()
    {
        Assert.Throws<NotSupportedException>(() => BuildPlan("SELECT id FROM main.customer"));
    }
}

// Zašto je problem 10 opasan: bez popravke ovi upiti su prolazili kao "bezbedni".
public class BuilderToHazardTests
{
    [Fact]
    public void AliasedSums_WithFanOut_AreReported()
    {
        var plan = BuildPlan(
            """
            SELECT customer.id, SUM(orders.amount) AS orders_total, SUM(payments.amount) AS payments_total
            FROM customer
            JOIN orders ON orders.customer_id = customer.id
            JOIN payments ON payments.customer_id = customer.id
            GROUP BY customer.id
            """);

        var findings = new HazardDetector().Detect(plan, new GrainAnalyzer(CustomerCatalog()));

        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => Assert.Equal(HazardFindingKind.FanOut, f.Kind));
    }

    [Fact]
    public void SumsWithoutGroupBy_WithFanOut_AreReported()
    {
        var plan = BuildPlan(
            """
            SELECT SUM(orders.amount), SUM(payments.amount)
            FROM customer
            JOIN orders ON orders.customer_id = customer.id
            JOIN payments ON payments.customer_id = customer.id
            """);

        var findings = new HazardDetector().Detect(plan, new GrainAnalyzer(CustomerCatalog()));

        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => Assert.Equal(HazardFindingKind.FanOut, f.Kind));
    }
}
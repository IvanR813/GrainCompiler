using System.Collections.Generic;
using System.Linq;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Semantics;

// RUNDA 2 (Korak 6): detekcija hazarda + problem 5 (tiho preskakanje).
public class HazardDetectorTests
{
    private static IReadOnlyList<AggregateVerdict> Detect(SchemaCatalog catalog, RelNode plan) =>
        new HazardDetector().Detect(plan, catalog).Where(v => v.Kind != VerdictKind.Safe).ToList();

    private static string[] BranchNames(AggregateVerdict finding) =>
        finding.MultipliedBy.ToArray();

    // ---- "Gotovo kad" iz uputstva (Korak 6) ----

    [Fact]
    public void FanOut_BothSumsAreMultipliedByTheOtherBranch()
    {
        var plan = BuildPlan(
            """
            SELECT customer.id, SUM(orders.amount), SUM(payments.amount)
            FROM customer
            JOIN orders ON orders.customer_id = customer.id
            JOIN payments ON payments.customer_id = customer.id
            GROUP BY customer.id
            """);

        var findings = Detect(CustomerCatalog(), plan);

        // NAPOMENA: uputstvo kaže "tačno jedan Hazard", ali OBA SUM-a su ugrožena:
        // orders.amount množe uplate, a payments.amount množe porudžbine. Nalaz je po agregatu.
        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => Assert.Equal(VerdictKind.FanOut, f.Kind));

        var byMeasureTable = findings.ToDictionary(f => ((ColumnRef)f.Aggregate.Argument!).Table!);
        Assert.Equal(new[] { "payments" }, BranchNames(byMeasureTable["orders"]));
        Assert.Equal(new[] { "orders" }, BranchNames(byMeasureTable["payments"]));
    }

    [Fact]
    public void SingleManyBranch_HasNoFinding()
    {
        var plan = BuildPlan(
            "SELECT c.id, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id");

        Assert.Empty(Detect(CustomerCatalog(), plan));
    }

    [Fact]
    public void Chain_ArtistAlbumTrack_HasNoFinding()
    {
        var plan = BuildPlan(
            """
            SELECT artist.name, SUM(track.milliseconds)
            FROM artist
            JOIN album ON album.artist_id = artist.id
            JOIN track ON track.album_id = album.id
            GROUP BY artist.name
            """);

        Assert.Empty(Detect(ChainCatalog(), plan));
    }

    // ---- Mera na "roditeljskoj" strani ----

    [Fact]
    public void ParentMeasure_WithManyBranch_IsFanOut()
    {
        var plan = BuildPlan(
            """
            SELECT c.id, SUM(c.credit_limit)
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            GROUP BY c.id
            """);

        var finding = Assert.Single(Detect(CustomerCatalog(), plan));

        Assert.Equal(VerdictKind.FanOut, finding.Kind);
        Assert.Equal(new[] { "o" }, BranchNames(finding));
    }

    // Stara provera ("predak po ParentUnit") je OVO tiho propuštala kao bezbedno.
    [Fact]
    public void ReversedJoin_MeasureOnParentSide_IsFanOut()
    {
        var plan = BuildPlan(
            """
            SELECT c.id, SUM(c.credit_limit)
            FROM orders o
            JOIN customer c ON o.customer_id = c.id
            GROUP BY c.id
            """);

        var finding = Assert.Single(Detect(CustomerCatalog(), plan));

        Assert.Equal(new[] { "o" }, BranchNames(finding));
    }

    [Fact]
    public void ReversedJoin_MeasureOnChildSide_IsSafe()
    {
        var plan = BuildPlan(
            """
            SELECT c.id, SUM(o.amount)
            FROM orders o
            JOIN customer c ON o.customer_id = c.id
            GROUP BY c.id
            """);

        Assert.Empty(Detect(CustomerCatalog(), plan));
    }

    // Stara provera je i OVO propuštala: orders i payments su braća preko customer,
    // ali je payments (po redosledu spajanja) bio "predak" od orders.
    [Fact]
    public void ChildJoinedFirst_ThenSiblingBranch_IsFanOut()
    {
        var plan = BuildPlan(
            """
            SELECT customer.id, SUM(orders.amount)
            FROM payments
            JOIN customer ON payments.customer_id = customer.id
            JOIN orders ON orders.customer_id = customer.id
            GROUP BY customer.id
            """);

        var finding = Assert.Single(Detect(CustomerCatalog(), plan));

        Assert.Equal(new[] { "payments" }, BranchNames(finding));
    }

    // ---- 1:1 veza (problem 6) ----

    [Fact]
    public void OneToOne_MeasureOnProfileSide_IsSafe()
    {
        var plan = BuildPlan(
            """
            SELECT customer.id, SUM(customer_profile.points)
            FROM customer
            JOIN customer_profile ON customer_profile.customer_id = customer.id
            GROUP BY customer.id
            """);

        Assert.Empty(Detect(CustomerCatalog(), plan));
    }

    [Fact]
    public void OneToOne_MeasureOnProfile_IsStillMultipliedByIndependentManyBranch()
    {
        var plan = BuildPlan(
            """
            SELECT customer.id, SUM(customer_profile.points)
            FROM customer
            JOIN customer_profile ON customer_profile.customer_id = customer.id
            JOIN orders ON orders.customer_id = customer.id
            GROUP BY customer.id
            """);

        var finding = Assert.Single(Detect(CustomerCatalog(), plan));

        Assert.Equal(new[] { "orders" }, BranchNames(finding));
    }

    // ---- Problem 5: nikad tiho "bezbedno" ----

    [Fact]
    public void AmbiguousUnqualifiedColumn_IsUnknown_NotSilentlySkipped()
    {
        // amount postoji i u orders i u payments
        var plan = BuildPlan(
            """
            SELECT customer.id, SUM(amount)
            FROM customer
            JOIN orders ON orders.customer_id = customer.id
            JOIN payments ON payments.customer_id = customer.id
            GROUP BY customer.id
            """);

        var finding = Assert.Single(Detect(CustomerCatalog(), plan));

        Assert.Equal(VerdictKind.Unknown, finding.Kind);
        Assert.Empty(finding.MultipliedBy);
    }

    [Fact]
    public void CountStar_CountsTheTableThatDeterminesAllOthers()
    {
        var input = Join(Scan("customer", "c"), Scan("orders", "o"), Eq(Col("o", "customer_id"), Col("c", "id")));
        var plan = AggregateOver(input, [Col("c", "id")], new AggregateExpr { Kind = AggregateKind.CountStar });

        var finding = Assert.Single(new HazardDetector().Detect(plan, CustomerCatalog()));

        Assert.Equal(VerdictKind.Safe, finding.Kind);
        Assert.Equal(["o"], finding.MeasureTables!);
    }

    // ---- Otporni agregati i prazni slučajevi ----

    [Fact]
    public void MinAndMax_AreNotReportedEvenWithFanOut()
    {
        var input = Join(Scan("customer", "c"), Scan("orders", "o"), Eq(Col("o", "customer_id"), Col("c", "id")));
        var plan = AggregateOver(input, [Col("c", "id")],
            new AggregateExpr { Kind = AggregateKind.Min, Argument = Col("c", "credit_limit") },
            new AggregateExpr { Kind = AggregateKind.Max, Argument = Col("c", "credit_limit") });

        Assert.Empty(Detect(CustomerCatalog(), plan));
    }

    [Fact]
    public void PlanWithoutAggregate_HasNoFinding()
    {
        Assert.Empty(Detect(CustomerCatalog(), BuildPlan("SELECT id FROM customer")));
    }
}
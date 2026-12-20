using System;
using System.Linq;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Semantics;

// RUNDA 2 (Korak 6, deo za analyzer): problemi 6 (inferer), 7 (smer), 8 (ON validacija), 9 (velika/mala slova).
public class GrainAnalyzerJoinTests
{
    [Fact]
    public void Join_CardinalityComesFromInferer_BothDirectionsWithEvidence()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());
        var plan = BuildPlan(
            "SELECT c.id, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id");
        analyzer.Analyze(AggregateOf(plan).Input);

        var orders = analyzer.GetUnit("o");

        Assert.Equal(CardinalityKind.Many, orders.FromParent!.Kind);   // customer -> orders
        Assert.Equal(CardinalityKind.One, orders.ToParent!.Kind);      // orders -> customer
        Assert.Equal(EvidenceLevel.Enforced, orders.FromParent.Evidence);
        Assert.Equal(EvidenceLevel.Enforced, orders.ToParent.Evidence);
    }

    [Fact]
    public void Join_OneToOne_DoesNotExtendGrain()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());
        var plan = BuildPlan(
            """
            SELECT customer.id, SUM(customer_profile.points)
            FROM customer
            JOIN customer_profile ON customer_profile.customer_id = customer.id
            GROUP BY customer.id
            """);

        var grain = analyzer.Analyze(AggregateOf(plan).Input);

        Assert.Equal(new[] { "customer" }, grain.Units.Select(u => u.TableName));
        Assert.Equal(CardinalityKind.One, analyzer.GetUnit("customer_profile").FromParent!.Kind);
    }

    // Problem 7: "FROM orders JOIN customer" - customer je zakačen na orders, ali je u bazi roditelj.
    [Fact]
    public void Join_ChildFirst_ParentIsOneInJoinDirectionButManyBackwards()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());
        var plan = BuildPlan(
            """
            SELECT customer.id, SUM(orders.amount)
            FROM orders
            JOIN customer ON orders.customer_id = customer.id
            GROUP BY customer.id
            """);

        var grain = analyzer.Analyze(AggregateOf(plan).Input);

        Assert.Equal(new[] { "orders" }, grain.Units.Select(u => u.TableName));
        var customer = analyzer.GetUnit("customer");
        Assert.Same(analyzer.GetUnit("orders"), customer.ParentUnit);
        Assert.Equal(CardinalityKind.One, customer.FromParent!.Kind);
        Assert.Equal(CardinalityKind.Many, customer.ToParent!.Kind);
    }

    [Fact]
    public void Join_UsesWhateverInfererIsInjected()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog(), new FixedInferer(CardinalityKind.Opt));
        var plan = Join(Scan("customer", "c"), Scan("orders", "o"), Eq(Col("o", "customer_id"), Col("c", "id")));

        var grain = analyzer.Analyze(plan);

        Assert.Single(grain.Units); // Opt ne proširuje grain
        Assert.Equal(CardinalityKind.Opt, analyzer.GetUnit("o").FromParent!.Kind);
    }

    // Problem 8: ON uslov mora povezivati TAČNO jednu novu tabelu sa već spojenom
    [Fact]
    public void Join_NeitherSideOfOnIsTheNewTable_ThrowsNotSupported()
    {
        var first = Join(Scan("customer", "c"), Scan("orders", "o"), Eq(Col("o", "customer_id"), Col("c", "id")));
        var second = Join(first, Scan("payments", "p"), Eq(Col("o", "customer_id"), Col("c", "id")));
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        Assert.Throws<NotSupportedException>(() => analyzer.Analyze(second));
    }

    [Fact]
    public void Join_BothSidesOfOnAreTheNewTable_ThrowsNotSupported()
    {
        var join = Join(Scan("customer", "c"), Scan("orders", "o"), Eq(Col("o", "id"), Col("o", "customer_id")));
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        Assert.Throws<NotSupportedException>(() => analyzer.Analyze(join));
    }

    [Fact]
    public void Join_UnknownAliasInOn_ThrowsNotSupportedWithClearMessage()
    {
        var join = Join(Scan("customer", "c"), Scan("orders", "o"), Eq(Col("o", "customer_id"), Col("zzz", "id")));
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var ex = Assert.Throws<NotSupportedException>(() => analyzer.Analyze(join));
        Assert.Contains("zzz", ex.Message);
    }

    [Fact]
    public void Join_WithoutMatchingForeignKey_ThrowsNotSupported()
    {
        // orders.id = customer.id: obe kolone su PK, ali to nije FK
        var join = Join(Scan("customer", "c"), Scan("orders", "o"), Eq(Col("o", "id"), Col("c", "id")));
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var ex = Assert.Throws<NotSupportedException>(() => analyzer.Analyze(join));
        Assert.Contains("FK", ex.Message);
    }

    // Problem 9 (deo u analyzer-u): SQL ne razlikuje velika i mala slova
    [Fact]
    public void Names_AreMatchedCaseInsensitively()
    {
        var join = Join(Scan("Customer", "C"), Scan("Orders", "O"), Eq(Col("O", "Customer_Id"), Col("C", "Id")));
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var grain = analyzer.Analyze(join);

        Assert.Equal(new[] { "Customer", "Orders" }, grain.Units.Select(u => u.TableName));
        Assert.Same(analyzer.GetUnit("C"), analyzer.GetUnit("c"));
    }

    [Fact]
    public void Scan_UnknownTable_ThrowsInvalidOperationWithName()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var ex = Assert.Throws<InvalidOperationException>(() => analyzer.Analyze(Scan("nope")));
        Assert.Contains("nope", ex.Message);
    }

    private sealed class FixedInferer(CardinalityKind kind) : ISchemaCardinalityInferer
    {
        public CardinalityFact InferFromForeignKey(ForeignKeyInfo fk, SchemaCatalog catalog, ForeignKeyDirection direction) =>
            new(kind, EvidenceLevel.Inferred, Provenance.SchemaForeignKey);
    }
}
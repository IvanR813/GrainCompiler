using System;
using System.Linq;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Semantics;

// RUNDA 1 (Korak 5): problemi 1-4 + "gotovo kad" test + lanac vs. nezavisne grane (problem 21).
public class GrainAnalyzerTests
{
    private const string FanOutSql =
        """
        SELECT customer.id, SUM(orders.amount), SUM(payments.amount)
        FROM customer
        JOIN orders ON orders.customer_id = customer.id
        JOIN payments ON payments.customer_id = customer.id
        GROUP BY customer.id
        """;

    private const string SingleBranchSql =
        """
        SELECT c.id, SUM(o.amount)
        FROM customer c
        JOIN orders o ON o.customer_id = c.id
        GROUP BY c.id
        """;

    private const string ChainSql =
        """
        SELECT artist.name, SUM(track.milliseconds)
        FROM artist
        JOIN album ON album.artist_id = artist.id
        JOIN track ON track.album_id = album.id
        GROUP BY artist.name
        """;

    // ---- "Gotovo kad" iz uputstva (Korak 5) ----

    [Fact]
    public void FanOut_InputGrainIsCustomerOrdersPayments_AggregateGrainIsCustomer()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());
        var aggregate = AggregateOf(BuildPlan(FanOutSql));

        var current = analyzer.Analyze(aggregate.Input);
        var afterAggregate = analyzer.Analyze(aggregate);

        Assert.Equal(new[] { "customer", "orders", "payments" }, current.Units.Select(u => u.TableName));
        Assert.Equal(new[] { "customer" }, afterAggregate.Units.Select(u => u.TableName));
    }

    [Fact]
    public void FanOut_OrdersAndPayments_AreIndependentBranchesOfCustomer()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());
        analyzer.Analyze(AggregateOf(BuildPlan(FanOutSql)).Input);

        var customer = analyzer.GetUnit("customer");
        Assert.Same(customer, analyzer.GetUnit("orders").ParentUnit);
        Assert.Same(customer, analyzer.GetUnit("payments").ParentUnit);
    }

    [Fact]
    public void SingleManyBranch_GrainIsCustomerTimesOrders()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());
        var aggregate = AggregateOf(BuildPlan(SingleBranchSql));

        var current = analyzer.Analyze(aggregate.Input);

        Assert.Equal(new[] { "customer", "orders" }, current.Units.Select(u => u.TableName));
        Assert.Equal(new[] { "customer" }, analyzer.Analyze(aggregate).Units.Select(u => u.TableName));
    }

    // Linearni lanac artist -> album -> track: svaka jedinica visi o prethodnoj (nema viljuške)
    [Fact]
    public void Chain_ArtistAlbumTrack_IsOneLinearLine()
    {
        var analyzer = new GrainAnalyzer(ChainCatalog());
        var aggregate = AggregateOf(BuildPlan(ChainSql));

        var current = analyzer.Analyze(aggregate.Input);

        Assert.Equal(new[] { "artist", "album", "track" }, current.Units.Select(u => u.TableName));
        Assert.Same(analyzer.GetUnit("artist"), analyzer.GetUnit("album").ParentUnit);
        Assert.Same(analyzer.GetUnit("album"), analyzer.GetUnit("track").ParentUnit);
        Assert.Equal(new[] { "artist" }, analyzer.Analyze(aggregate).Units.Select(u => u.TableName));
    }

    // ---- Problem 1: dve instance korenskog GrainUnit-a ----

    [Fact]
    public void Scan_GrainContainsTheSameUnitInstanceThatIsRegisteredByAlias()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var grain = analyzer.Analyze(Scan("customer", "c"));

        Assert.Same(analyzer.GetUnit("c"), Assert.Single(grain.Units));
    }

    [Fact]
    public void Join_GrainUnitsAreTheSameInstancesAsRegisteredUnits()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var grain = analyzer.Analyze(AggregateOf(BuildPlan(FanOutSql)).Input);

        Assert.Same(analyzer.GetUnit("customer"), grain.Units[0]);
        Assert.Same(analyzer.GetUnit("orders"), grain.Units[1]);
        Assert.Same(analyzer.GetUnit("payments"), grain.Units[2]);
    }

    // ---- Problem 2: Analyze(AggregateNode) mora sam da analizira ulaz ----

    [Fact]
    public void Aggregate_CanBeAnalyzedWithoutAnalyzingItsInputFirst()
    {
        var aggregate = AggregateOver(Scan("customer", "c"), [Col("c", "id")]);
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var grain = analyzer.Analyze(aggregate);

        Assert.Equal("customer", Assert.Single(grain.Units).TableName);
    }

    // ---- Problem 3: ProjectNode ----

    [Fact]
    public void Project_HasTheSameGrainAsItsInput()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());
        var plan = BuildPlan(FanOutSql);

        var grain = analyzer.Analyze(plan);

        Assert.Same(analyzer.Analyze(AggregateOf(plan)), grain);
    }

    [Fact]
    public void Project_OverSimpleScan_DoesNotThrow()
    {
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var grain = analyzer.Analyze(BuildPlan("SELECT id FROM customer"));

        Assert.Equal("customer", Assert.Single(grain.Units).TableName);
    }

    // ---- Problem 4: GROUP BY ključevi ----

    [Fact]
    public void GroupBy_KeysFromTwoTables_GiveBothUnits()
    {
        var input = Join(Scan("customer", "c"), Scan("orders", "o"), Eq(Col("o", "customer_id"), Col("c", "id")));
        var aggregate = AggregateOver(input, [Col("c", "id"), Col("o", "id")]);
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        var grain = analyzer.Analyze(aggregate);

        Assert.Equal(new[] { "customer", "orders" }, grain.Units.Select(u => u.TableName));
    }

    [Fact]
    public void GroupBy_TwoKeysFromSameTable_GiveOneUnit()
    {
        var aggregate = AggregateOver(Scan("customer", "c"), [Col("c", "id"), Col("c", "name")]);
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        Assert.Single(analyzer.Analyze(aggregate).Units);
    }

    [Fact]
    public void GroupBy_NonColumnKey_ThrowsNotSupported()
    {
        var aggregate = AggregateOver(Scan("customer", "c"), [new Literal { Value = 1.0 }]);
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        Assert.Throws<NotSupportedException>(() => analyzer.Analyze(aggregate));
    }

    [Fact]
    public void GroupBy_ColumnWithoutTablePrefix_ThrowsNotSupported()
    {
        var aggregate = AggregateOver(Scan("customer", "c"), [new ColumnRef { Column = "id" }]);
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        Assert.Throws<NotSupportedException>(() => analyzer.Analyze(aggregate));
    }

    [Fact]
    public void GroupBy_NoKeys_GivesEmptyGrain()
    {
        var aggregate = AggregateOver(Scan("customer", "c"), []);
        var analyzer = new GrainAnalyzer(CustomerCatalog());

        Assert.Empty(analyzer.Analyze(aggregate).Units);
    }
}
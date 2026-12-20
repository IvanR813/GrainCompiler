using System.Collections.Generic;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using Xunit;

namespace GrainCompiler.Tests.Frontend;

public class RelNodeBuilderProjectionTests
{
    // §18 — "Raw SQL, jedna Many grana": lanac artist -> album -> track,
    // tretiran kao JEDNA (linearna) grana, ne kao dve nezavisne. Ovo je
    // primer koji handoff fajl eksplicitno traži da se doda ako nije već
    // pokriven testovima.
    private const string SingleBranchSql =
        """
        SELECT artist.name, SUM(track.milliseconds)
        FROM artist
        JOIN album ON album.artist_id = artist.id
        JOIN track ON track.album_id = album.id
        GROUP BY artist.name
        """;

    // §18 — "Raw SQL, dve nezavisne Many grane (fan-out primer)".
    private const string FanOutSql =
        """
        SELECT customer.id, SUM(orders.amount), SUM(payments.amount)
        FROM customer
        JOIN orders ON orders.customer_id = customer.id
        JOIN payments ON payments.customer_id = customer.id
        GROUP BY customer.id
        """;

    [Fact]
    public void SingleBranchExample_BuildsProjectNodeOverAggregate()
    {
        var plan = BuildPlan(SingleBranchSql);

        var project = Assert.IsType<ProjectNode>(plan);
        var aggregate = Assert.IsType<AggregateNode>(project.Input);

        Assert.Equal(2, CountJoins(aggregate.Input));
        Assert.Equal(
            new HashSet<string> { "artist", "album", "track" },
            CollectScanTableNames(aggregate.Input));

        var groupColumn = Assert.IsType<ColumnRef>(Assert.Single(aggregate.GroupKeys));
        Assert.Equal("artist", groupColumn.Table);
        Assert.Equal("name", groupColumn.Column);

        var aggregateExpr = Assert.Single(aggregate.Aggregates);
        Assert.Equal(AggregateKind.Sum, aggregateExpr.Kind);
        var aggregateArg = Assert.IsType<ColumnRef>(aggregateExpr.Argument);
        Assert.Equal("track", aggregateArg.Table);
        Assert.Equal("milliseconds", aggregateArg.Column);

        // Ovo je tačno deo koji je do sada nedostajao: obična
        // (neagregatna) projektovana kolona sad je vidljiva u RelNode planu.
        var projectedColumn = Assert.IsType<ColumnRef>(Assert.Single(project.Columns));
        Assert.Equal("artist", projectedColumn.Table);
        Assert.Equal("name", projectedColumn.Column);
    }

    [Fact]
    public void FanOutExample_BuildsProjectNodeOverAggregateWithTwoSums()
    {
        var plan = BuildPlan(FanOutSql);

        var project = Assert.IsType<ProjectNode>(plan);
        var aggregate = Assert.IsType<AggregateNode>(project.Input);

        Assert.Equal(2, CountJoins(aggregate.Input));
        Assert.Equal(
            new HashSet<string> { "customer", "orders", "payments" },
            CollectScanTableNames(aggregate.Input));

        Assert.Equal(2, aggregate.Aggregates.Count);
        Assert.All(aggregate.Aggregates, a => Assert.Equal(AggregateKind.Sum, a.Kind));

        var projectedColumn = Assert.IsType<ColumnRef>(Assert.Single(project.Columns));
        Assert.Equal("customer", projectedColumn.Table);
        Assert.Equal("id", projectedColumn.Column);
    }

    private static RelNode BuildPlan(string sql)
    {
        var statement = new SqlFrontend().Parse(sql);
        return new RelNodeBuilder().Build(statement);
    }

    private static int CountJoins(RelNode node) => node switch
    {
        JoinNode join => 1 + CountJoins(join.Left) + CountJoins(join.Right),
        FilterNode filter => CountJoins(filter.Input),
        _ => 0
    };

    private static HashSet<string> CollectScanTableNames(RelNode node)
    {
        var names = new HashSet<string>();
        Collect(node, names);
        return names;

        static void Collect(RelNode node, ISet<string> names)
        {
            switch (node)
            {
                case ScanNode scan:
                    names.Add(scan.TableName);
                    break;
                case JoinNode join:
                    Collect(join.Left, names);
                    Collect(join.Right, names);
                    break;
                case FilterNode filter:
                    Collect(filter.Input, names);
                    break;
            }
        }
    }
}
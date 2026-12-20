using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Xunit;

namespace GrainCompiler.Tests.Semantics;

// Tabela iz §6, red po red.
public class AggregateSensitivityTests
{
    [Theory]
    [InlineData(AggregateKind.Sum, false, true)]
    [InlineData(AggregateKind.CountStar, false, true)]
    [InlineData(AggregateKind.CountExpr, false, true)]
    [InlineData(AggregateKind.Avg, false, true)]
    [InlineData(AggregateKind.Min, false, false)]
    [InlineData(AggregateKind.Max, false, false)]
    [InlineData(AggregateKind.CountDistinct, false, false)]
    [InlineData(AggregateKind.AvgDistinct, false, false)]
    [InlineData(AggregateKind.Sum, true, false)]
    public void IsDuplicationSensitive_FollowsSection6Table(AggregateKind kind, bool distinct, bool expected)
    {
        Assert.Equal(expected, AggregateSensitivity.IsDuplicationSensitive(kind, distinct));
    }
}
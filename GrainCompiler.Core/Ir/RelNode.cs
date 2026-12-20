using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Ir
{
    // Grain/Cardinality anotacije NISU polja na RelNode-u: drži ih GrainAnalyzer u side-table-u
    // (_grainByNode), da IR ostane čist i nepromenljiv.
    public abstract class RelNode
    {

    }
    public sealed class ScanNode : RelNode
    {
        public required string TableName { get; init; }
        public string? Alias { get; init; }
    }
    public enum JoinKind { Inner, Left }

    public sealed class JoinNode : RelNode
    {
        public required RelNode Left { get; init; }
        public required RelNode Right { get; init; }
        public required JoinKind Kind { get; init; }
        public required Expr On { get; init; }
    }
    public sealed class FilterNode : RelNode
    {
        public required RelNode Input { get; init; }
        public required Expr Predicate { get; init; }
    }
    public sealed class  AggregateNode : RelNode
    {
        public required RelNode Input { get; init; }
        public required IReadOnlyList<Expr> GroupKeys { get; init; }
        public required IReadOnlyList<AggregateExpr> Aggregates { get; init; }
    }
    public sealed class ProjectNode : RelNode
    {
        public required RelNode Input { get; init; }
        public required IReadOnlyList<Expr> Columns { get; init; }
    }

}

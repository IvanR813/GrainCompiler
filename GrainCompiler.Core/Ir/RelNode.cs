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
    /// Jedna stavka SELECT liste, redom kojim je napisana (P10).
    public abstract class OutputItem
    {
        public string? Alias { get; init; }
    }

    /// Obična kolona (ili drugi izraz koji nije agregat).
    public sealed class ExprOutput : OutputItem
    {
        public required Expr Expr { get; init; }
    }

    /// Agregat. Pokazuje na ISTI objekat koji je u AggregateNode.Aggregates, pa se poredi po referenci.
    public sealed class AggregateOutput : OutputItem
    {
        public required AggregateExpr Aggregate { get; init; }
    }

    public sealed class ProjectNode : RelNode
    {
        public required RelNode Input { get; init; }
        public required IReadOnlyList<OutputItem> Items { get; init; }

        /// Samo neagregatne stavke; ostavljeno zbog starijih testova.
        public IReadOnlyList<Expr> Columns => Items.OfType<ExprOutput>().Select(i => i.Expr).ToList();
    }

}

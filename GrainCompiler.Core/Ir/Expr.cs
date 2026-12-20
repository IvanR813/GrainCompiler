using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace GrainCompiler.Core.Ir
{

    public abstract class Expr { }

    public sealed class ColumnRef : Expr
    {
        public string? Table { get; init; }   // null ako kolona nema prefiks (npr. "id" bez "c.")
        public required string Column { get; init; }
    }

    public sealed class Literal : Expr
    {
        public required object Value { get; init; }
    }

    public sealed class Comparison : Expr
    {
        public required Expr Left { get; init; }
        public required string Op { get; init; }   // "=", "<", ">", "<=", ">=", "<>"
        public required Expr Right { get; init; }
    }

    public sealed class Conjunction : Expr
    {
        public required IReadOnlyList<Expr> Items { get; init; }
    }

    public sealed class OpaquePredicate : Expr
    {
        public required string Sql { get; init; }
    }

    public sealed class InList : Expr
    {
        public required Expr Target { get; init; }
        public required IReadOnlyList<Literal> Values { get; init; }
    }

    public enum AggregateKind { Sum, CountStar, CountExpr, CountDistinct, Avg, AvgDistinct, Min, Max }

    public sealed class AggregateExpr
    {
        public required AggregateKind Kind { get; init; }
        public Expr? Argument { get; init; }   // null za COUNT(*)
        public bool Distinct { get; init; }
    }
}

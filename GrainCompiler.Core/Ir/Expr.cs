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

        /// Tekst literala tačno kako je napisan u upitu ("42", "'Ana'"). SqlWriter ga piše nazad
        /// bez ikakve konverzije, pa se ne gubi tačnost velikih celih brojeva (P11).
        public string? Sql { get; init; }
    }

    public sealed class Comparison : Expr
    {
        public required Expr Left { get; init; }
        public required string Op { get; init; }   // "=", "<", ">", "<=", ">=", "<>"
        public required Expr Right { get; init; }
    }

    /// Aritmetika u argumentu agregata: SUM(i.qty * p.price). Op je "+", "-", "*" ili "/".
    public sealed class Arithmetic : Expr
    {
        public required Expr Left { get; init; }
        public required string Op { get; init; }
        public required Expr Right { get; init; }
    }

    public sealed class Conjunction : Expr
    {
        public required IReadOnlyList<Expr> Items { get; init; }
    }

    /// Uslov koji analiza ne razume (LIKE, >, OR...). Filter samo uklanja redove, pa ne smeta dokazu.
    public sealed class OpaquePredicate : Expr
    {
        public required string Sql { get; init; }

        /// Kolone koje se pominju u uslovu. Pre-agregacija po njima zna kojoj tabeli uslov pripada.
        public IReadOnlyList<ColumnRef> Columns { get; init; } = [];
    }

    /// Izraz koji analiza ne razume, ali zna koje kolone koristi: CASE WHEN ..., CAST(...), ROUND(...), a || b.
    /// Za razliku od Arithmetic, za njega NE znamo da je NULL kad je neka kolona NULL.
    public sealed class OpaqueExpr : Expr
    {
        public required string Sql { get; init; }
        public IReadOnlyList<ColumnRef> Columns { get; init; } = [];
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

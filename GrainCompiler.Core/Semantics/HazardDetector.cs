using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;
using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    public enum VerdictKind
    {
        /// <summary>Dokazano: red mere se u svojoj grupi pojavljuje najviše jednom (ili agregat nije osetljiv).</summary>
        Safe,

        /// <summary>Bar jedna tabela može da ponovi red mere unutar iste grupe.</summary>
        FanOut,

        /// <summary>Ne zna se šta je mera. Nikad se ne tumači kao bezbedno (§4.2).</summary>
        Unknown
    }

    /// <param name="MultipliedBy">Aliasi tabela koje mogu da ponove red mere (prazno osim za FanOut).</param>
    /// <param name="Steps">Koraci dokaza, redom kojim su tabele postale određene (za Explain).</param>
    public sealed record AggregateVerdict(
        AggregateExpr Aggregate,
        VerdictKind Kind,
        IReadOnlyList<string> MultipliedBy,
        IReadOnlyList<DerivationStep> Steps,
        string Explanation);

    public sealed class HazardDetector
    {
        /// Tačno jedna presuda za SVAKI agregat u planu, i za bezbedne.
        public IReadOnlyList<AggregateVerdict> Detect(RelNode plan, SchemaCatalog catalog)
        {
            var verdicts = new List<AggregateVerdict>();
            foreach (var agg in FindAggregates(plan))
            {
                var facts = QueryFacts.From(agg.Input, catalog);
                foreach (var aggregate in agg.Aggregates)
                    verdicts.Add(Check(aggregate, agg.GroupKeys, facts));
            }
            return verdicts;
        }

        private static AggregateVerdict Check(AggregateExpr aggregate, IReadOnlyList<Expr> groupKeys, QueryFacts facts)
        {
            if (!AggregateSensitivity.IsDuplicationSensitive(aggregate.Kind, aggregate.Distinct))
                return new(aggregate, VerdictKind.Safe, [], [], "agregat nije osetljiv na dupliranje redova");

            if (aggregate.Argument is not ColumnRef argument)
                return Unknown(aggregate, "argument nije prosta kolona, pa se mera ne može odrediti");
            if (facts.Resolve(argument) is not { Table: { } measure } column)
                return Unknown(aggregate, $"kolona '{argument.Column}' ne postoji ili je dvosmislena");

            // Ključ koji ne umemo da razrešimo se izostavlja: manje poznatih kolona = oprezniji zaključak.
            var keys = groupKeys.OfType<ColumnRef>().Select(facts.Resolve).OfType<ColumnRef>();
            var rows = new RowDetermination(facts, measure, keys);
            var multipliedBy = rows.Undetermined.ToList();

            // Safe važi i bez nerazrešenog ključa, ali FanOut ne: možda bi baš taj ključ odredio tabelu.
            if (multipliedBy.Count > 0 && groupKeys.Any(k => k is not ColumnRef c || facts.Resolve(c) is null))
                return Unknown(aggregate, "GROUP BY sadrži alias ili izraz koji ne umem da razrešim");

            return multipliedBy.Count == 0
                ? new(aggregate, VerdictKind.Safe, [], rows.Steps,
                      $"svaki red tabele '{measure}' ulazi u svoju grupu najviše jednom")
                : new(aggregate, VerdictKind.FanOut, multipliedBy, rows.Steps,
                      $"{measure}.{column.Column} može da se ponovi zbog: {string.Join(", ", multipliedBy)}");
        }

        private static AggregateVerdict Unknown(AggregateExpr aggregate, string reason) =>
            new(aggregate, VerdictKind.Unknown, [], [], reason);

        private static IEnumerable<AggregateNode> FindAggregates(RelNode node)
        {
            switch (node)
            {
                case AggregateNode agg:
                    foreach (var inner in FindAggregates(agg.Input)) yield return inner;
                    yield return agg;
                    break;
                case ProjectNode project:
                    foreach (var inner in FindAggregates(project.Input)) yield return inner;
                    break;
                case FilterNode filter:
                    foreach (var inner in FindAggregates(filter.Input)) yield return inner;
                    break;
                case JoinNode join:
                    foreach (var inner in FindAggregates(join.Left)) yield return inner;
                    foreach (var inner in FindAggregates(join.Right)) yield return inner;
                    break;
            }
        }
    }
}
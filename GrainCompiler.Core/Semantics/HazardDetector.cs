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
    /// <param name="Measure">Razrešena kolona mere (sa prefiksom); null za COUNT(*) i Unknown.</param>
    /// <param name="Proof">Ceo dokaz, da Explain može da pita i šta je bilo poznato o neodređenim tabelama.</param>
    public sealed record AggregateVerdict(
        AggregateExpr Aggregate,
        VerdictKind Kind,
        IReadOnlyList<string> MultipliedBy,
        IReadOnlyList<DerivationStep> Steps,
        string Explanation,
        ColumnRef? Measure = null,
        RowDetermination? Proof = null,
        IReadOnlyList<string>? MeasureTables = null,
        Expr? MeasureExpr = null)
    {
        /// Koraci dokaza koji se oslanjaju na ključ koji baza NE garantuje (S2). Presuda Safe važi samo dok oni važe.
        public IEnumerable<DerivationStep> Assumptions =>
            Steps.Where(s => s.Key.Evidence != EvidenceLevel.Enforced);
    }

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
            // COUNT(*) nema kolonu, pa nema ni "red mere": broji redove spoja.
            if (aggregate.Kind == AggregateKind.CountStar)
            {
                if (facts.Tables.Count == 1)
                    return new(aggregate, VerdictKind.Safe, [], [], "COUNT(*) nad jednom tabelom broji njene redove");
                return Unknown(aggregate,
                    "COUNT(*) broji redove spoja, a ne redove neke tabele; napiši COUNT(t.kolona) ili COUNT(DISTINCT t.kljuc)");
            }

            // Argument može biti izraz (S1): skupi sve kolone i razreši im tabele.
            var columns = new List<ColumnRef>();
            if (!CollectColumns(aggregate.Argument!, facts, columns))
                return Unknown(aggregate, "neka kolona u argumentu ne postoji ili je dvosmislena");

            var measureTables = columns.Select(c => c.Table!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var measureExpr = Qualify(aggregate.Argument!, facts);
            var single = aggregate.Argument is ColumnRef ? columns[0] : null;

            if (measureTables.Count == 0)
            {
                // SUM(1) i slično: nema reda mere, kao COUNT(*).
                if (facts.Tables.Count == 1)
                    return new(aggregate, VerdictKind.Safe, [], [], "argument bez kolone nad jednom tabelom", null, null, [], measureExpr);
                return Unknown(aggregate, "argument bez kolone broji redove spoja, a ne redove neke tabele");
            }

            if (!AggregateSensitivity.IsDuplicationSensitive(aggregate.Kind, aggregate.Distinct))
                return new(aggregate, VerdictKind.Safe, [], [], "agregat nije osetljiv na dupliranje redova",
                           single, null, measureTables, measureExpr);

            // Ključ koji ne umemo da razrešimo se izostavlja: manje poznatih kolona = oprezniji zaključak.
            var keys = groupKeys.OfType<ColumnRef>().Select(facts.Resolve).OfType<ColumnRef>();
            var rows = new RowDetermination(facts, measureTables, keys);
            var multipliedBy = rows.Undetermined.ToList();
            var what = SqlText(measureExpr);

            return multipliedBy.Count == 0
                ? new(aggregate, VerdictKind.Safe, [], rows.Steps,
                      $"svaki red mere ({string.Join(" × ", measureTables)}) ulazi u svoju grupu najviše jednom",
                      single, rows, measureTables, measureExpr)
                : new(aggregate, VerdictKind.FanOut, multipliedBy, rows.Steps,
                      $"{what} može da se ponovi zbog: {string.Join(", ", multipliedBy)}",
                      single, rows, measureTables, measureExpr);
        }

        private static bool CollectColumns(Expr expr, QueryFacts facts, List<ColumnRef> into)
        {
            switch (expr)
            {
                case ColumnRef c:
                    var resolved = facts.Resolve(c);
                    if (resolved is null) return false;
                    into.Add(resolved);
                    return true;
                case Arithmetic a:
                    return CollectColumns(a.Left, facts, into) && CollectColumns(a.Right, facts, into);
                default:
                    return true;   // literal
            }
        }

        /// Kopija izraza u kojoj svaka kolona ima prefiks tabele (za SQL koji pišu popravke).
        private static Expr Qualify(Expr expr, QueryFacts facts) => expr switch
        {
            ColumnRef c => facts.Resolve(c) ?? c,
            Arithmetic a => new Arithmetic { Left = Qualify(a.Left, facts), Op = a.Op, Right = Qualify(a.Right, facts) },
            _ => expr
        };

        private static string SqlText(Expr expr) => expr switch
        {
            ColumnRef c => $"{c.Table}.{c.Column}",
            Literal l => l.Sql ?? l.Value.ToString() ?? "",
            Arithmetic a => $"({SqlText(a.Left)} {a.Op} {SqlText(a.Right)})",
            _ => "?"
        };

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
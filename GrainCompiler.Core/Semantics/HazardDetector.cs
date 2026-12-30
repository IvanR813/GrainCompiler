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
        /// Blok u kom je agregat ("glavni upit", "WITH totals", "podupit d").
        public string Block { get; init; } = "glavni upit";

        /// Mera je ponovljena već u ranijem bloku. Dok se to ne reši, nijedna popravka ne daje tačan zbir.
        public bool RepeatedEarlier { get; init; }

        /// Koraci dokaza koji se oslanjaju na ključ koji baza NE garantuje (S2). Presuda Safe važi samo dok oni važe.
        public IEnumerable<DerivationStep> Assumptions =>
            Steps.Where(s => !s.Key.Proven);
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

                // Ako red neke tabele određuje redove svih ostalih, spoj ima najviše po jedan red za svaki njen red,
                // pa se tačno zna šta je prebrojano: "concert JOIN stadium" broji koncerte.
                var groupColumns = groupKeys.OfType<ColumnRef>().Select(facts.Resolve).OfType<ColumnRef>().ToList();
                foreach (var alias in facts.Tables.Keys.Where(a => !facts.MaybeEmpty.Contains(a)))
                {
                    var byRow = new RowDetermination(facts, [alias], groupColumns);
                    if (!byRow.Undetermined.Any())
                        return new(aggregate, VerdictKind.Safe, [], byRow.Steps, $"COUNT(*) ovde broji redove tabele {alias}: svaki je u spoju najviše jednom",
                                   null, byRow, [alias]);
                }
                if (facts.MaybeEmpty.Count > 0)
                    return Unknown(aggregate,
                        "COUNT(*) uz LEFT JOIN broji i red bez para, pa kupac bez porudžbina dobija 1 umesto 0; napiši COUNT(t.kolona)");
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

            // Mera iz ranijeg bloka u kom je ista vrednost već ponovljena: spoljni upit to više ne može da vidi.
            if (columns.FirstOrDefault(c => facts.ColumnOf(c).RepeatedBy is not null) is { } repeated)
                return Unknown(aggregate,
                    $"{repeated.Table}.{repeated.Column} je ponovljena već u bloku koji je pravi ({facts.ColumnOf(repeated).RepeatedBy}); " +
                    "saberi je u tom bloku, ili izbaci spoj iz njega") with { RepeatedEarlier = true };

            // Ključ koji ne umemo da razrešimo se izostavlja: manje poznatih kolona = oprezniji zaključak.
            var keys = groupKeys.OfType<ColumnRef>().Select(facts.Resolve).OfType<ColumnRef>().ToList();

            // Prosek jedne iste vrednosti je ta vrednost, koliko god puta se ponovila: AVG(c.limit) ... GROUP BY c.id.
            // (Našla potraga za kontraprimerima: za ovakve upite kontraprimer nikad nije postojao.)
            if (aggregate.Kind == AggregateKind.Avg)
            {
                var group = new RowDetermination(facts, [], keys);
                if (columns.All(group.IsKnown) && group.Steps.All(s => s.Key.Proven))
                    return new(aggregate, VerdictKind.Safe, [], group.Steps, "vrednost je ista u celoj grupi, pa ponavljanje ne menja prosek",
                               single, null, measureTables, measureExpr);
            }

            // Izraz sa +, -, *, / je NULL čim je neka kolona NULL, pa prazni redovi LEFT JOIN-a ne utiču na zbir.
            // Za CASE, COALESCE i slično to ne važi: vrednost može postojati i kad je tabela prazna.
            var measureFacts = IsNullWhenColumnIsNull(aggregate.Argument!) ? facts.WhenPresent(measureTables) : facts;
            var rows = new RowDetermination(measureFacts, measureTables, keys);
            var multipliedBy = rows.Undetermined.ToList();
            var what = SqlText(measureExpr);

            // Mera iz više tabela je jasna samo ako red jedne od njih određuje ostale (stavka određuje proizvod).
            // Inače se vrednost iz jedne tabele broji po redu druge: SUM(CASE WHEN p.nacin = 'kes' THEN o.iznos END).
            if (multipliedBy.Count == 0 && measureTables.Count > 1
                && !measureTables.Any(t => !new RowDetermination(measureFacts, [t], keys).Undetermined.Any()))
                return Unknown(aggregate,
                    $"mera spaja tabele {string.Join(" i ", measureTables)}, a red nijedne ne određuje red druge, pa se ista vrednost može sabrati više puta");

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
                case OpaqueExpr o:
                    return o.Columns.All(c => CollectColumns(c, facts, into));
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

        private static bool IsNullWhenColumnIsNull(Expr expr) => expr switch
        {
            OpaqueExpr => false,
            Arithmetic a => IsNullWhenColumnIsNull(a.Left) && IsNullWhenColumnIsNull(a.Right),
            _ => true
        };

        private static string SqlText(Expr expr) => expr switch
        {
            OpaqueExpr o => o.Sql,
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
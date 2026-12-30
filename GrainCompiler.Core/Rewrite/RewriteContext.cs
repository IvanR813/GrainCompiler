using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;

namespace GrainCompiler.Core.Rewrite
{
    /// <summary>Jedan predlog ispravljenog upita. Sql je gotov tekst koji se može izvršiti.</summary>
    public sealed record RewriteCandidate(string Strategy, string Sql, string Description)
    {
        /// Upit koji se poredi sa tačnim rezultatom: isti kao Sql, ali bez ORDER BY i LIMIT i sa vidljivim
        /// kolonama za sortiranje. Uz iste vrednosti u njima, i prikaz je isti.
        public string CheckedSql { get; init; } = Sql;
    }

    /// <summary>Ishod jednog pokušaja: ili kandidat, ili razlog zašto strategija ne može da se primeni.</summary>
    public sealed record RewriteResult(string Strategy, RewriteCandidate? Candidate, string? NotApplicableReason)
    {
        public static RewriteResult NotApplicable(string strategy, string reason) => new(strategy, null, reason);
    }

    /// <summary>
    /// Zajednički interfejs svih strategija popravke. Nova strategija = nova klasa koja ga implementira;
    /// pipeline ih sve pozove i sve kandidate pošalje na proveru.
    /// </summary>
    public interface IRewriter
    {
        string Name { get; }
        RewriteResult Rewrite(RewriteContext context);
    }

    /// <summary>
    /// Sve što popravci treba, izračunato jednom: delovi plana, razrešene kolone i presude.
    /// Popravke ne parsiraju i ne analiziraju ništa same.
    /// </summary>
    public sealed class RewriteContext
    {
        public required PlanParts Parts { get; init; }
        public required SchemaCatalog Catalog { get; init; }
        public required QueryFacts Facts { get; init; }
        public required IReadOnlyList<AggregateVerdict> Verdicts { get; init; }

        /// GROUP BY ključevi sa razrešenim prefiksom tabele; null ako neki ključ nije kolona.
        public required IReadOnlyList<ColumnRef>? GroupKeys { get; init; }

        public AggregateNode Aggregate => Parts.Aggregate ?? throw new InvalidOperationException("Upit nema agregat.");

        public static RewriteContext Create(RelNode plan, SchemaCatalog catalog, IReadOnlyList<AggregateVerdict> verdicts)
        {
            var parts = PlanParts.Of(plan);
            var facts = QueryFacts.From(parts.Input, catalog);

            List<ColumnRef>? keys = [];
            foreach (var key in parts.Aggregate?.GroupKeys ?? [])
            {
                var resolved = key is ColumnRef column ? facts.Resolve(column) : null;
                if (resolved is null) { keys = null; break; }
                keys.Add(resolved);
            }

            return new RewriteContext { Parts = parts, Catalog = catalog, Facts = facts, Verdicts = verdicts, GroupKeys = keys };
        }

        public AggregateVerdict VerdictFor(AggregateExpr aggregate) =>
            Verdicts.First(v => ReferenceEquals(v.Aggregate, aggregate));

        /// Indeks GROUP BY ključa koji odgovara izlaznoj koloni, ili -1.
        public int GroupIndexOf(ColumnRef column)
        {
            var resolved = Facts.Resolve(column);
            if (resolved is null || GroupKeys is null) return -1;
            for (var i = 0; i < GroupKeys.Count; i++)
            {
                if (Same(GroupKeys[i].Table!, resolved.Table!) && Same(GroupKeys[i].Column, resolved.Column))
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// Kolone koje jednoznačno određuju red tabele i nikad nisu NULL: prvi ključ koji baza garantuje i
        /// čije su sve kolone NOT NULL. Ključ viđen samo u podacima se ne koristi: popravka ne sme da
        /// zavisi od pretpostavke. Ako takvog nema, SQLite-ov rowid (radi za svaku tabelu koja nije WITHOUT ROWID, a
        /// WITHOUT ROWID tabela uvek ima PK koji je NOT NULL, pa tu ne stižemo).
        /// </summary>
        ///
        /// Rezultat bloka nema rowid. Ako nema ni ključ, isti red ne može da se prepozna: vraća se null.
        public IReadOnlyList<string>? IdentityColumns(string alias)
        {
            var table = Facts.Tables[alias];
            var key = table.Keys.FirstOrDefault(
                k => k.Proven && (k.NullSafe || k.Columns.All(c => !table.FindColumn(c)!.IsNullable)));
            if (key is not null) return key.Columns;
            return table.IsDerived ? null : ["rowid"];
        }

        public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}

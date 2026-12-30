using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// Rezultat jednog bloka opisan kao tabela, da bi sledeći blok mogao da ga koristi kao svaku drugu.
    /// Najvažniji deo su KLJUČEVI rezultata:
    ///
    ///   agregat bez GROUP BY      → tačno jedan red, pa je ključ prazan skup kolona {}
    ///   GROUP BY g1, g2           → {g1, g2}, ili uži skup koji određuje grupu
    ///   SELECT bez agregata       → skup izlaznih kolona koji određuje po jedan red SVAKE tabele iz spoja
    ///
    /// Sva tri slučaja su isto pitanje za RowDetermination: ako dva izlazna reda imaju iste vrednosti u
    /// skupu K, moraju li nastati iz istog reda (grupe) spoja? Zato ovde nema nove logike, samo pretraga.
    /// </summary>
    public static class DerivedTable
    {
        public static TableInfo Infer(string name, RelNode plan, SchemaCatalog catalog)
        {
            var parts = PlanParts.Of(plan);
            var facts = QueryFacts.From(parts.Input, catalog);

            var columns = new List<ColumnInfo>();
            var candidates = new List<(string OutputName, ColumnRef Source)>();   // izlazne kolone koje smeju u ključ

            foreach (var item in parts.Project.Items)
            {
                var outputName = item.Alias!;   // QueryAnalyzer je već dodelio ime svakoj stavci
                if (columns.Any(c => string.Equals(c.Name, outputName, StringComparison.OrdinalIgnoreCase)))
                    throw new NotSupportedException($"Blok '{name}' ima dve kolone sa imenom '{outputName}'; dodaj AS.");

                if (item is ExprOutput { Expr: ColumnRef column })
                {
                    var source = facts.Resolve(column)
                                 ?? throw new NotSupportedException($"Kolona '{column.Column}' u bloku '{name}' ne postoji ili je dvosmislena.");
                    var info = facts.ColumnOf(source);
                    if (!info.HasBinaryCollation)
                        throw new NotSupportedException($"Kolona '{outputName}' bloka '{name}' ima posebnu kolaciju (npr. NOCASE), a to preko granice bloka nije podržano.");

                    columns.Add(info with
                    {
                        Name = outputName, IsNullable = facts.CanBeNull(source),
                        RepeatedBy = WhyRepeated([source], parts, facts)
                    });
                    candidates.Add((outputName, source));
                }
                else
                {
                    // Agregat ili izraz: tip nije poznat (kao ni SQLite-u), a NULL je moguć svuda osim kod COUNT-a.
                    var isCount = item is AggregateOutput
                    {
                        Aggregate.Kind: AggregateKind.CountStar or AggregateKind.CountExpr or AggregateKind.CountDistinct
                    };
                    columns.Add(new ColumnInfo(outputName, "", IsNullable: !isCount)
                    {
                        RepeatedBy = item is ExprOutput e ? WhyRepeated(ColumnsIn(e.Expr, facts), parts, facts) : null
                    });
                }
            }

            return new TableInfo(name, columns, InheritedForeignKeys(name, facts, candidates),
                                 FindKeys(parts, facts, candidates)) { IsDerived = true };
        }

        /// Kolona koja je u tabeli bila strani ključ to je i u rezultatu bloka: vrednosti su iste, samo je ime drugo.
        private static List<ForeignKeyInfo> InheritedForeignKeys(string name, QueryFacts facts,
                                                                 List<(string OutputName, ColumnRef Source)> candidates)
        {
            var result = new List<ForeignKeyInfo>();
            foreach (var (alias, table) in facts.Tables)
            {
                foreach (var key in table.ForeignKeys)
                {
                    var outputs = key.FromColumns.Select(column => candidates.FirstOrDefault(c =>
                        string.Equals(c.Source.Table, alias, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(c.Source.Column, column, StringComparison.OrdinalIgnoreCase)).OutputName).ToList();
                    if (outputs.All(o => o is not null))   // strani ključ od više kolona važi samo ceo
                        result.Add(key with { FromTable = name, FromColumns = outputs });
                }
            }
            return result;
        }

        /// <summary>
        /// Da li se jedan red izvorne tabele može naći u VIŠE redova ovog bloka? Fiksira se taj red i pita se
        /// da li je time određen i red bloka: sve ostale tabele, odnosno (uz GROUP BY) svi ključevi grupe.
        /// </summary>
        private static string? WhyRepeated(IReadOnlyList<ColumnRef> sources, PlanParts parts, QueryFacts facts)
        {
            if (sources.Count == 0) return null;
            var inherited = sources.Select(s => facts.ColumnOf(s).RepeatedBy).FirstOrDefault(r => r is not null);
            if (inherited is not null) return inherited;   // već ponovljeno u ranijem bloku

            var tables = sources.Select(s => s.Table!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var rows = new RowDetermination(facts.WhenPresent(tables), tables, []);
            var from = string.Join(" × ", tables);

            if (parts.Aggregate is null)
                return rows.Undetermined.Any() ? $"red iz {from} se ponavlja zbog {string.Join(", ", rows.Undetermined)}" : null;

            var open = parts.Aggregate.GroupKeys.OfType<ColumnRef>().Select(facts.Resolve).OfType<ColumnRef>()
                            .Where(k => !rows.IsKnown(k)).Select(k => $"{k.Table}.{k.Column}").ToList();
            return open.Count > 0 ? $"red iz {from} ulazi u više grupa zbog {string.Join(", ", open)}" : null;
        }

        private static List<ColumnRef> ColumnsIn(Expr expr, QueryFacts facts) => expr switch
        {
            ColumnRef c => facts.Resolve(c) is { } resolved ? [resolved] : [],
            OpaqueExpr o => [.. o.Columns.SelectMany(c => ColumnsIn(c, facts))],
            Arithmetic a => [.. ColumnsIn(a.Left, facts), .. ColumnsIn(a.Right, facts)],
            _ => []
        };

        private static List<KeyInfo> FindKeys(PlanParts parts, QueryFacts facts,
                                              List<(string OutputName, ColumnRef Source)> candidates)
        {
            if (parts.Aggregate is { GroupKeys.Count: 0 })
                return [Key([], EvidenceLevel.Inferred)];

            var groupKeys = new List<ColumnRef>();
            foreach (var key in parts.Aggregate?.GroupKeys ?? [])
            {
                if (key is not ColumnRef column || facts.Resolve(column) is not { } resolved) return [];
                groupKeys.Add(resolved);
            }

            // Da li vrednosti ovih izlaznih kolona određuju red? Vraća najslabiji korišćen dokaz, ili null.
            EvidenceLevel? Determines(IReadOnlyList<(string OutputName, ColumnRef Source)> subset)
            {
                var rows = new RowDetermination(facts, [], subset.Select(c => c.Source));
                var determined = parts.Aggregate is not null
                    ? groupKeys.All(rows.IsKnown)
                    : !rows.Undetermined.Any();
                if (!determined) return null;

                var weak = rows.Steps.Where(s => !s.Key.Proven).Select(s => s.Key.Evidence).ToList();
                if (weak.Contains(EvidenceLevel.Observed)) return EvidenceLevel.Observed;
                return weak.Count > 0 ? EvidenceLevel.Declared : EvidenceLevel.Inferred;
            }

            var keys = new List<KeyInfo>();
            void TryAdd(IReadOnlyList<(string OutputName, ColumnRef Source)> subset)
            {
                var names = subset.Select(c => c.OutputName).ToList();
                var covered = keys.Any(k => k.Proven && k.Columns.All(names.Contains));   // nadskup ne donosi ništa
                if (!covered && Determines(subset) is { } evidence) keys.Add(Key(names, evidence));
            }

            // 1) pojedinačne kolone  2) parovi  3) sve kolone, pa izbacuj jednu po jednu dok još određuju red
            foreach (var c in candidates) TryAdd([c]);
            for (var i = 0; i < candidates.Count; i++)
                for (var j = i + 1; j < candidates.Count; j++)
                    TryAdd([candidates[i], candidates[j]]);

            if (candidates.Count > 2 && Determines(candidates) is not null)
            {
                var minimal = candidates.ToList();
                foreach (var c in candidates)
                {
                    var without = minimal.Where(m => m != c).ToList();
                    if (Determines(without) is not null) minimal = without;
                }
                TryAdd(minimal);
            }
            return keys;
        }

        // NullSafe: grupa sa NULL ključem postoji najviše jednom, za razliku od UNIQUE kolone u SQLite-u.
        private static KeyInfo Key(IReadOnlyList<string> columns, EvidenceLevel evidence) =>
            new(KeyKind.Derived, columns) { Evidence = evidence, NullSafe = true };
    }
}

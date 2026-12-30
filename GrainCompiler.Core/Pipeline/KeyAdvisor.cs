using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Core.Pipeline
{
    public enum KeySupport
    {
        /// <summary>Podaci poštuju taj ključ: verovatno samo nije zapisan u šemi.</summary>
        Holds,
        /// <summary>Podaci ga krše: umnožavanje je stvarno, i ključ nije rešenje.</summary>
        Contradicted,
        /// <summary>Premalo redova da bi podaci nešto značili.</summary>
        TooFewRows,
        /// <summary>"Tabela" je rezultat WITH dela ili podupita, pa ključ ne može da se doda.</summary>
        IntermediateResult
    }

    /// <param name="Evidence">Konkretan nalaz iz podataka, npr. "customer_id = 7 postoji u 3 reda".</param>
    public sealed record KeySuggestion(string Block, string Table, IReadOnlyList<string> Columns, KeySupport Support, string Evidence)
    {
        /// Naredba koja bi ključ zapisala u bazu. Alat je samo prikazuje, nikad je ne izvršava.
        public string? CreateIndexSql => Support != KeySupport.Holds ? null
            : $"CREATE UNIQUE INDEX {Quote($"ux_{Table}_{string.Join("_", Columns)}")} ON {Quote(Table)} ({string.Join(", ", Columns.Select(Quote))});";

        private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>
    /// Odgovara na pitanje "da li je fan-out stvaran, ili u šemi samo nedostaje ključ?".
    ///
    /// Tabela je napravila fan-out zato što su joj poznate neke kolone, ali nijedan njen ključ. Zato se proba
    /// pretpostavka: "te poznate kolone JESU ključ". Ako bi presuda tada postala bezbedna, gledaju se podaci:
    ///   - poštuju pretpostavku → predloži da se ključ zapiše u bazu;
    ///   - krše je              → pokaži vrednost koja se ponavlja: umnožavanje je stvarno.
    /// </summary>
    public static class KeyAdvisor
    {
        public static IReadOnlyList<KeySuggestion> Suggest(SqliteConnection db, IReadOnlyList<AnalyzedBlock> blocks)
        {
            var result = new List<KeySuggestion>();
            foreach (var block in blocks)
            {
                foreach (var verdict in block.Verdicts.Where(v => v.Kind == VerdictKind.FanOut))
                {
                    foreach (var (table, columns) in MissingKeys(block, verdict))
                    {
                        if (result.Any(r => r.Table == table.Name && r.Columns.SequenceEqual(columns))) continue;
                        var suggestion = Check(db, block, table, columns);
                        if (!result.Any(r => r.Table == suggestion.Table && r.Columns.SequenceEqual(suggestion.Columns)))
                            result.Add(suggestion);
                    }
                }
            }
            return result;
        }

        /// Ključevi uz koje bi presuda bila bezbedna; prazno ako nikakav ključ ne pomaže.
        private static IEnumerable<(TableInfo Table, IReadOnlyList<string> Columns)> MissingKeys(AnalyzedBlock block, AggregateVerdict verdict)
        {
            var proof = verdict.Proof!;

            // Pretpostavi NAJŠIRI mogući ključ (sve poznate kolone) za svaku neodređenu tabelu odjednom.
            // Ako ni to nije dovoljno, nije dovoljan ni jedan uži.
            var catalog = block.Catalog;
            foreach (var alias in verdict.MultipliedBy)
            {
                var known = proof.KnownColumns(alias);
                if (known.Count == 0) return [];   // tabela uopšte nije povezana sa merom
                var table = catalog.Tables[proof.Facts.Tables[alias].Name];
                catalog = catalog.With(table with
                {
                    Keys = [.. table.Keys, new KeyInfo(KeyKind.Unique, known) { Evidence = EvidenceLevel.Declared }]
                });
            }

            // Isti detektor, nad katalogom sa pretpostavljenim ključevima.
            var again = new HazardDetector().Detect(block.Plan, catalog).First(v => ReferenceEquals(v.Aggregate, verdict.Aggregate));
            if (again.Kind != VerdictKind.Safe) return [];

            // Zanimaju nas samo pretpostavke koje su u dokazu zaista upotrebljene.
            return again.Assumptions
                .Where(s => verdict.MultipliedBy.Contains(s.Alias, StringComparer.OrdinalIgnoreCase))
                .Select(s => (block.Catalog.Tables[proof.Facts.Tables[s.Alias].Name], s.Key.Columns))
                .ToList();
        }

        private static KeySuggestion Check(SqliteConnection db, AnalyzedBlock block, TableInfo table, IReadOnlyList<string> columns)
        {
            KeySuggestion Result(IReadOnlyList<string> key, KeySupport support, string evidence) =>
                new(block.Source.Label, table.Name, key, support, evidence);

            if (table.IsDerived)
                return Result(columns, KeySupport.IntermediateResult,
                    $"'{table.Name}' može da vrati više redova za iste vrednosti ({string.Join(", ", columns)}); saberi ga po tim kolonama");

            if (!KeyDiscovery.IsUniqueAndNotNull(db, table.Name, columns))
                return Result(columns, KeySupport.Contradicted, Example(db, table.Name, columns));

            var rows = KeyDiscovery.RowCount(db, table.Name);
            if (rows < KeyDiscovery.MinimumRows)
                return Result(columns, KeySupport.TooFewRows, $"tabela ima samo {rows} redova");

            // Najširi ključ važi; možda važi i uži, a uži je korisniji. Izbacuj kolonu po kolonu.
            var smallest = columns.ToList();
            foreach (var column in columns)
            {
                var without = smallest.Where(c => c != column).ToList();
                if (without.Count > 0 && KeyDiscovery.IsUniqueAndNotNull(db, table.Name, without)) smallest = without;
            }
            return Result(smallest, KeySupport.Holds, $"u svih {rows} redova vrednosti su različite");
        }

        /// Vrednost koja se najviše puta ponavlja; ako takve nema, ključ je oboren NULL-om.
        private static string Example(SqliteConnection db, string table, IReadOnlyList<string> columns)
        {
            var list = string.Join(", ", columns.Select(Quote));
            var notNull = string.Join(" AND ", columns.Select(c => $"{Quote(c)} IS NOT NULL"));
            var rows = ResultSet.Run(db, $"SELECT {list}, COUNT(*) FROM {Quote(table)} WHERE {notNull} " +
                                         $"GROUP BY {list} HAVING COUNT(*) > 1 ORDER BY COUNT(*) DESC LIMIT 1").Rows;
            if (rows.Count == 0) return "neki redovi imaju NULL u tim kolonama";
            var values = columns.Select((c, i) => $"{c} = {rows[0][i]}");
            return $"{string.Join(", ", values)} postoji u {rows[0][^1]} redova";
        }

        private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    }
}

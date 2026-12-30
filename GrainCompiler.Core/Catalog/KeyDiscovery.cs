using Microsoft.Data.Sqlite;

namespace GrainCompiler.Core.Catalog
{
    /// <summary>
    /// Ključevi kojih nema u šemi (S2). Dva izvora:
    ///  1. podaci: kolona (ili par kolona) u kojoj nijedna vrednost nije NULL i nijedna se ne ponavlja
    ///     → ključ sa oznakom Observed;
    ///  2. korisnik: lista "tabela: kolona, kolona" → Declared; ako podaci kažu suprotno → Conflict.
    ///
    /// Rezultat je NOV katalog; postojeći se ne menja. Presuda koja se osloni na ovakav ključ to
    /// prijavljuje kao pretpostavku (AggregateVerdict.Assumptions), jer baza ne garantuje da će tako i ostati.
    /// </summary>
    public static class KeyDiscovery
    {
        /// Ispod ovoliko redova jedinstvenost u podacima ne govori skoro ništa, pa se ne prijavljuje.
        public const int MinimumRows = 20;

        public static SchemaCatalog Discover(SqliteConnection db, SchemaCatalog catalog,
                                             IReadOnlyDictionary<string, IReadOnlyList<string[]>>? declared = null)
        {
            var tables = new Dictionary<string, TableInfo>(StringComparer.OrdinalIgnoreCase);

            foreach (var table in catalog.Tables.Values)
            {
                var keys = table.Keys.ToList();

                // Korisnikovi ključevi: proveri ih na podacima.
                if (declared is not null && declared.TryGetValue(table.Name, out var userKeys))
                {
                    foreach (var columns in userKeys)
                    {
                        var holds = IsUniqueAndNotNull(db, table.Name, columns);
                        keys.Add(new KeyInfo(KeyKind.Unique, columns)
                        {
                            Evidence = holds ? EvidenceLevel.Declared : EvidenceLevel.Conflict
                        });
                    }
                }

                // Ključevi iz podataka: pojedinačne kolone, pa parovi, ali samo ako tabela nije već
                // pokrivena užim ključem (nadskup ključa ne donosi ništa novo).
                if (RowCount(db, table.Name) >= MinimumRows)
                {
                    var candidates = table.Columns.Select(c => new[] { c.Name })
                        .Concat(from a in table.Columns
                                from b in table.Columns
                                where string.CompareOrdinal(a.Name, b.Name) < 0
                                select new[] { a.Name, b.Name });

                    foreach (var columns in candidates)
                    {
                        var covered = keys.Any(k => k.Usable && k.Columns.All(c => columns.Contains(c, StringComparer.OrdinalIgnoreCase)));
                        if (!covered && IsUniqueAndNotNull(db, table.Name, columns))
                            keys.Add(new KeyInfo(KeyKind.Unique, columns) { Evidence = EvidenceLevel.Observed });
                    }
                }

                tables[table.Name] = table with { Keys = keys };
            }

            return new SchemaCatalog { Tables = tables, ForeignKeysEnforced = catalog.ForeignKeysEnforced };
        }

        private static bool IsUniqueAndNotNull(SqliteConnection db, string table, IReadOnlyList<string> columns)
        {
            var list = string.Join(", ", columns.Select(Quote));
            var notNull = string.Join(" AND ", columns.Select(c => $"{Quote(c)} IS NOT NULL"));
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                SELECT (SELECT COUNT(*) FROM {Quote(table)}) =
                       (SELECT COUNT(*) FROM (SELECT DISTINCT {list} FROM {Quote(table)} WHERE {notNull}))
                """;
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        }

        private static long RowCount(SqliteConnection db, string table)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {Quote(table)}";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    }
}

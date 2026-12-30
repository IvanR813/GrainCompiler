using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GrainCompiler.Core.Catalog
{
    /// <summary>
    /// Čita šemu iz žive SQLite baze (PRAGMA-e) u model iz CatalogTypes.cs.
    ///
    /// Runda 4 (problemi 16-19 + katalog-deo problema 9):
    ///  - ključevi su SKUPOVI kolona (KeyInfo), ne flagovi po koloni;
    ///  - PK se čita iz table_info.pk (ne iz indeksa), pa INTEGER PRIMARY KEY jeste ključ;
    ///  - složeni PK / UNIQUE su JEDAN ključ sa više kolona;
    ///  - delimični UNIQUE indeksi i indeksi nad izrazom NE ulaze u ključeve;
    ///  - REFERENCES t (bez kolone) => ciljne kolone su PK ciljne tabele;
    ///  - imena u PRAGMA-ma idu pod navodnike;
    ///  - Tables je case-insensitive rečnik, ForeignKeyInfo.ToTable je kanonsko ime iz kataloga.
    ///
    /// Čitanje je u DVA prolaza: (1) kolone + ključevi svih tabela, (2) FK-ovi - jer implicitna
    /// meta FK-a (REFERENCES t) traži PK ciljne tabele, koja možda još nije pročitana.
    /// </summary>
    public sealed class SchemaCatalog
    {
        public IReadOnlyDictionary<string, TableInfo> Tables { get; init; } = null!;
        public bool ForeignKeysEnforced { get; init; }

        /// Kopija kataloga sa još jednom tabelom. Postojeći katalog se ne menja.
        public SchemaCatalog With(TableInfo table)
        {
            var tables = new Dictionary<string, TableInfo>(Tables, StringComparer.OrdinalIgnoreCase)
            {
                [table.Name] = table
            };
            return new SchemaCatalog { Tables = tables, ForeignKeysEnforced = ForeignKeysEnforced };
        }

        public static SchemaCatalog FromSqlite(SqliteConnection connection)
        {
            var foreignKeysEnforced = ReadForeignKeysEnforced(connection);

            // Prolaz 1: kolone i ključevi
            var rawTables = new List<RawTable>();
            foreach (var tableName in GetTableNames(connection))
            {
                var (columns, primaryKey) = ReadColumns(connection, tableName);
                var keys = ReadKeys(connection, tableName, primaryKey);
                rawTables.Add(new RawTable(tableName, columns, keys));
            }

            var rawByName = rawTables.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

            // Prolaz 2: FK-ovi (znamo PK svake tabele)
            var tables = new Dictionary<string, TableInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in rawTables)
            {
                var foreignKeys = ReadForeignKeys(connection, raw.Name, rawByName);
                tables[raw.Name] = new TableInfo(raw.Name, raw.Columns, foreignKeys, raw.Keys);
            }

            return new SchemaCatalog
            {
                Tables = tables,
                ForeignKeysEnforced = foreignKeysEnforced
            };
        }

        private sealed record RawTable(string Name, List<ColumnInfo> Columns, List<KeyInfo> Keys)
        {
            public IReadOnlyList<string> PrimaryKey =>
                Keys.FirstOrDefault(k => k.Kind == KeyKind.PrimaryKey)?.Columns ?? Array.Empty<string>();
        }

        // Identifikator pod dvostrukim navodnicima (unutrašnji " se udvostručuje) - radi za
        // imena sa razmacima i rezervisanim rečima.
        private static string Quote(string identifier) =>
            "\"" + identifier.Replace("\"", "\"\"") + "\"";

        private static bool ReadForeignKeysEnforced(SqliteConnection connection)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys;";
            var result = cmd.ExecuteScalar();
            return result != null && Convert.ToInt64(result) == 1;
        }

        private static List<string> GetTableNames(SqliteConnection connection)
        {
            var names = new List<string>();
            using var cmd = connection.CreateCommand();
            // '_' je u LIKE-u džoker, pa se escape-uje: izbacuje se samo sqlite_* (interne tabele)
            cmd.CommandText = @"SELECT name FROM sqlite_master
                                WHERE type = 'table' AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
                                ORDER BY name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                names.Add(reader.GetString(0));
            return names;
        }

        /// <returns>Kolone tabele + kolone njenog PK-a (po redosledu u ključu; prazno ako PK ne postoji).</returns>
        private static (List<ColumnInfo> Columns, List<string> PrimaryKey) ReadColumns(
            SqliteConnection connection, string tableName)
        {
            var raw = new List<(string Name, string Type, bool NotNull, int Pk)>();

            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA table_info({Quote(tableName)})";
                using var reader = cmd.ExecuteReader();
                var iName = reader.GetOrdinal("name");
                var iType = reader.GetOrdinal("type");
                var iNotNull = reader.GetOrdinal("notnull");
                var iPk = reader.GetOrdinal("pk");
                while (reader.Read())
                {
                    raw.Add((reader.GetString(iName),
                             reader.GetString(iType),
                             reader.GetInt32(iNotNull) == 1,
                             reader.GetInt32(iPk)));
                }
            }

            // pk > 0 je 1-bazirana pozicija kolone u PK-u
            var pkColumns = raw.Where(c => c.Pk > 0).OrderBy(c => c.Pk).ToList();

            // Problem 16: jedna kolona tipa tačno INTEGER u PK-u je alias za rowid - SQLite za nju
            // javlja notnull = 0, ali ona ne može biti NULL.
            var hasRowidAlias = pkColumns.Count == 1
                && string.Equals(pkColumns[0].Type, "INTEGER", StringComparison.OrdinalIgnoreCase)
                && !HasPrimaryKeyIndex(connection, tableName);

            var columns = raw
                .Select(c => new ColumnInfo(
                    c.Name,
                    c.Type,
                    IsNullable: !(c.NotNull || (hasRowidAlias && c.Pk > 0)),
                    HasBinaryCollation: ReadCollation(connection, tableName, c.Name) == "BINARY"))
                .ToList();

            return (columns, pkColumns.Select(c => c.Name).ToList());
        }

        private static List<KeyInfo> ReadKeys(
            SqliteConnection connection, string tableName, IReadOnlyList<string> primaryKey)
        {
            var keys = new List<KeyInfo>();

            // PK dolazi iz table_info (probl. 16), ne iz indeksa
            if (primaryKey.Count > 0)
                keys.Add(new KeyInfo(KeyKind.PrimaryKey, primaryKey));

            // 1) Sva imena kandidat-indeksa; čitanje se završi pre sledeće naredbe
            var indexNames = new List<string>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA index_list({Quote(tableName)})";
                using var reader = cmd.ExecuteReader();
                var iName = reader.GetOrdinal("name");
                var iUnique = reader.GetOrdinal("unique");
                var iOrigin = reader.GetOrdinal("origin");
                var iPartial = reader.GetOrdinal("partial");
                while (reader.Read())
                {
                    if (reader.GetInt32(iUnique) != 1) continue;
                    // delimični UNIQUE važi samo za deo redova => nije ključ cele tabele
                    if (reader.GetInt32(iPartial) == 1) continue;
                    // origin 'pk' je autoindeks PK-a, već uzet iz table_info
                    if (reader.GetString(iOrigin) == "pk") continue;
                    indexNames.Add(reader.GetString(iName));
                }
            }

            // 2) Kolone svakog indeksa = JEDAN ključ (probl. 17/18)
            foreach (var indexName in indexNames)
            {
                var columns = new List<string>();
                var hasExpression = false;

                using var cmd = connection.CreateCommand();
                cmd.CommandText = $"PRAGMA index_info({Quote(indexName)})";
                using var reader = cmd.ExecuteReader();
                var iName = reader.GetOrdinal("name");
                while (reader.Read())
                {
                    // ime je NULL za izraz (cid = -2) i za rowid (cid = -1)
                    if (reader.IsDBNull(iName)) { hasExpression = true; continue; }
                    columns.Add(reader.GetString(iName));
                }

                if (!hasExpression && columns.Count > 0)
                    keys.Add(new KeyInfo(KeyKind.Unique, columns));
            }

            return keys;
        }

        private static List<ForeignKeyInfo> ReadForeignKeys(
            SqliteConnection connection, string tableName, IReadOnlyDictionary<string, RawTable> tables)
        {
            // PRAGMA foreign_key_list: jedan red po koloni FK-a; složeni FK dele isti "id", "seq" je redosled.
            var rows = new List<(int Id, int Seq, string ToTable, string From, string? To)>();

            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA foreign_key_list({Quote(tableName)})";
                using var reader = cmd.ExecuteReader();
                var iId = reader.GetOrdinal("id");
                var iSeq = reader.GetOrdinal("seq");
                var iTable = reader.GetOrdinal("table");
                var iFrom = reader.GetOrdinal("from");
                var iTo = reader.GetOrdinal("to");
                while (reader.Read())
                {
                    rows.Add((reader.GetInt32(iId),
                              reader.GetInt32(iSeq),
                              reader.GetString(iTable),
                              reader.GetString(iFrom),
                              reader.IsDBNull(iTo) ? null : reader.GetString(iTo)));
                }
            }

            var result = new List<ForeignKeyInfo>();
            foreach (var group in rows.GroupBy(r => r.Id).OrderBy(g => g.Key))
            {
                var ordered = group.OrderBy(r => r.Seq).ToList();
                var fromColumns = ordered.Select(r => r.From).ToList();

                var rawTarget = ordered[0].ToTable;
                tables.TryGetValue(rawTarget, out var target);
                var toTable = target?.Name ?? rawTarget;   // kanonsko ime iz kataloga (probl. 9)

                IReadOnlyList<string> toColumns;
                if (ordered.All(r => r.To is not null))
                {
                    toColumns = ordered.Select(r => r.To!).ToList();
                }
                else if (target is not null && target.PrimaryKey.Count == fromColumns.Count)
                {
                    // Problem 19: REFERENCES t bez liste kolona => PK ciljne tabele
                    toColumns = target.PrimaryKey;
                }
                else
                {
                    // Ciljna tabela se ne može razrešiti: prazno => analyzer FK glasno ne prepoznaje
                    toColumns = Array.Empty<string>();
                }

                result.Add(new ForeignKeyInfo(tableName, fromColumns, toTable, toColumns));
            }

            return result;
        }
        // Pravi alias za rowid nema poseban indeks. "INTEGER PRIMARY KEY DESC" ga ima, i dozvoljava NULL.
        private static bool HasPrimaryKeyIndex(SqliteConnection connection, string tableName)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA index_list({Quote(tableName)})";
            using var reader = cmd.ExecuteReader();
            var iOrigin = reader.GetOrdinal("origin");
            while (reader.Read())
                if (reader.GetString(iOrigin) == "pk") return true;
            return false;
        }

        // Nijedna PRAGMA ne vraća kolaciju kolone, pa se pita sam SQLite.
        private static string ReadCollation(SqliteConnection connection, string tableName, string columnName)
        {
            var code = SQLitePCL.raw.sqlite3_table_column_metadata(connection.Handle, "main", tableName, columnName,
                out _, out var collation, out _, out _, out _);
            return code == SQLitePCL.raw.SQLITE_OK ? collation.ToUpperInvariant() : "?";   // "?" = ne znamo => oprezno
        }
    }
}
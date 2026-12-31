using System.Text;
using GrainCompiler.Core.Catalog;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Core.Verify
{
    /// <summary>
    /// Pravi male baze sa ISTOM šemom kao prava baza, napunjene nasumičnim podacima.
    ///
    /// Šema se ne izmišlja nego se prepisuje: CREATE TABLE i CREATE INDEX iskazi se čitaju iz sqlite_master
    /// prave baze i izvrše u novoj, praznoj bazi. Tako važe isti PK, UNIQUE, NOT NULL, kolacije i CHECK-ovi.
    ///
    /// Vrednosti se biraju iz malog skupa (1, 2, 3 ili 'a', 'b', 'c'), da bi se JOIN-ovi zaista pogađali
    /// i da bi umnožavanje redova bilo verovatno. Red koji krši neko ograničenje se preskače (INSERT OR IGNORE).
    /// FK se namerno ne proverava: pravilo za presudu se ne oslanja na FK, pa i baza sa "siročićima" mora da prođe.
    /// </summary>
    public sealed class TestDatabaseFactory
    {
        private readonly IReadOnlyList<string> _schemaSql;
        private readonly SchemaCatalog _catalog;

        public TestDatabaseFactory(SqliteConnection source, SchemaCatalog catalog)
        {
            _catalog = catalog;

            var statements = new List<string>();
            using var cmd = source.CreateCommand();
            cmd.CommandText = """
                SELECT sql FROM sqlite_master
                WHERE type IN ('table', 'index') AND sql IS NOT NULL AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
                ORDER BY rowid
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                statements.Add(reader.GetString(0));
            // Ključevi koje baza ne sprovodi (Observed/Declared) dobijaju UNIQUE indeks u test bazama:
            // proveravamo popravku pod istom pretpostavkom pod kojom je presuda doneta (S2).
            foreach (var table in catalog.Tables.Values)
                foreach (var key in table.Keys.Where(k => k.Usable && !k.Proven))
                    statements.Add($"CREATE UNIQUE INDEX IF NOT EXISTS {Quote("assumed_" + table.Name + "_" + string.Join("_", key.Columns))} " +
                                   $"ON {Quote(table.Name)} ({string.Join(", ", key.Columns.Select(Quote))})");
            _schemaSql = statements;
        }

        public SqliteConnection CreateEmpty()
        {
            var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            // SQLite koji dolazi uz Microsoft.Data.Sqlite ima FK uključen podrazumevano; ovde ga gasimo namerno.
            Execute(db, "PRAGMA foreign_keys = OFF");
            foreach (var statement in _schemaSql)
                Execute(db, statement);
            return db;
        }

        public SqliteConnection CreateRandom(Random random, int maxRowsPerTable = 4)
        {
            var db = CreateEmpty();

            foreach (var table in _catalog.Tables.Values)
            {
                var rows = random.Next(0, maxRowsPerTable + 1);
                for (var r = 0; r < rows; r++)
                    InsertRandomRow(db, table, random);
            }

            return db;
        }

        /// Baza krojena po upitu (vidi QueryShape). Red koji krši neko ograničenje se preskače, kao i kod nasumične.
        public SqliteConnection CreateShaped(Random random, QueryShape shape)
        {
            var db = CreateEmpty();
            foreach (var (table, values) in shape.CreateRows(random))
                InsertRow(db, table, values);
            return db;
        }

        private static void InsertRandomRow(SqliteConnection db, TableInfo table, Random random) =>
            InsertRow(db, table, table.Columns.Select(c => (object?)RandomValue(c, random)).ToArray());

        private static void InsertRow(SqliteConnection db, TableInfo table, object?[] values)
        {
            using var cmd = db.CreateCommand();
            var names = table.Columns.Select(c => Quote(c.Name));
            var parameters = table.Columns.Select((_, i) => "@p" + i);
            cmd.CommandText = $"INSERT OR IGNORE INTO {Quote(table.Name)} ({string.Join(", ", names)}) " +
                              $"VALUES ({string.Join(", ", parameters)})";

            for (var i = 0; i < table.Columns.Count; i++)
                cmd.Parameters.AddWithValue("@p" + i, values[i] ?? DBNull.Value);

            cmd.ExecuteNonQuery();
        }

        private static object RandomValue(ColumnInfo column, Random random)
        {
            if (column.IsNullable && random.Next(5) == 0)
                return DBNull.Value;

            var n = random.Next(1, 4);
            return column.ComparisonGroup == ComparisonGroup.Text ? ((char)('a' + n - 1)).ToString() : n;
        }

        /// Sadržaj baze kao INSERT iskazi koje korisnik može da nalepi u svoju praznu bazu sa istom šemom.
        public string Dump(SqliteConnection db)
        {
            var text = new StringBuilder();
            foreach (var table in ParentsFirst())
            {
                var rows = ResultSet.Run(db, $"SELECT * FROM {Quote(table.Name)}").Rows;
                if (rows.Count == 0) continue;

                var values = rows.Select(row => "(" + string.Join(", ", row.Select(SqlLiteral)) + ")");
                text.AppendLine($"INSERT INTO {Quote(table.Name)} VALUES {string.Join(", ", values)};");
            }
            var inserts = text.ToString().TrimEnd();

            // Test baze ne proveravaju strane ključeve, pa red može da pokazuje na nepostojeći (vidi opis klase).
            // Umesto da se to nagađa, naredbe se izvrše u praznoj bazi u kojoj je provera uključena.
            using var strict = CreateEmpty();
            Execute(strict, "PRAGMA foreign_keys = ON");
            try
            {
                Execute(strict, inserts);
                return inserts;
            }
            catch (SqliteException)
            {
                return "PRAGMA foreign_keys = OFF;  -- neki red pokazuje na red koji ne postoji\n" + inserts;
            }
        }

        /// Tabele tako da ona na koju strani ključ pokazuje dođe pre one koja pokazuje. Katalog ih drži po abecedi.
        private List<TableInfo> ParentsFirst()
        {
            var ordered = new List<TableInfo>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in _catalog.Tables.Values) Visit(table);
            return ordered;

            void Visit(TableInfo table)
            {
                if (!visited.Add(table.Name)) return;   // već obrađena, ili strani ključevi idu u krug
                foreach (var key in table.ForeignKeys)
                    if (_catalog.Tables.TryGetValue(key.ToTable, out var parent)) Visit(parent);
                ordered.Add(table);
            }
        }

        private static string SqlLiteral(object? value) => value switch
        {
            null => "NULL",
            string s => "'" + s.Replace("'", "''") + "'",
            _ => ResultSet.Canon(value)
        };

        internal static void Execute(SqliteConnection db, string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    }
}

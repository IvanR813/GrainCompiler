using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;
using SqlParser.Ast;

namespace GrainCompiler.Core.Verify
{
    /// Izvor tačnog rezultata sa kojim Verifier poredi upite.
    public interface IOracle
    {
        ResultSet Expected(SqliteConnection db);
    }

    /// <summary>
    /// Tačan rezultat upita od više blokova. Blokovi se računaju redom, a TAČAN rezultat svakog se upiše u
    /// privremenu tabelu sa imenom bloka. Sledeći blok ga odatle čita kao svaku drugu tabelu.
    ///
    /// Dve koristi od pravih tabela: greška iz jednog bloka ne prelazi u sledeći, a svaki red rezultata
    /// dobija rowid, pa BlockOracle i kod blokova prepoznaje "isti red" na isti način kao kod tabela.
    /// </summary>
    public sealed class Oracle : IOracle
    {
        private readonly List<(BlockOracle Oracle, TableInfo? Output)> _blocks = [];

        public Oracle(Statement statement, SchemaCatalog catalog)
            : this(QueryAnalyzer.Analyze(statement, catalog))
        {
        }

        public Oracle(IReadOnlyList<AnalyzedBlock> blocks)
        {
            foreach (var block in blocks)
                _blocks.Add((new BlockOracle(block.Source.Statement, block.Plan, block.Catalog), block.Output));
        }

        public ResultSet Expected(SqliteConnection db)
        {
            var created = new List<string>();
            try
            {
                foreach (var (oracle, output) in _blocks)
                {
                    var rows = oracle.Expected(db);
                    if (output is null) return rows;   // glavni upit je poslednji
                    CreateTable(db, output, rows);
                    created.Add(output.Name);
                }
                throw new InvalidOperationException("Upit nema glavni blok.");
            }
            finally
            {
                foreach (var name in created)
                    TestDatabaseFactory.Execute(db, $"DROP TABLE temp.{Quote(name)}");
            }
        }

        private static void CreateTable(SqliteConnection db, TableInfo table, ResultSet rows)
        {
            // Tip kolone se prepisuje, jer od njega zavisi kako SQLite poredi vrednosti (npr. 1 i '1').
            var columns = table.Columns.Select(c => $"{Quote(c.Name)} {c.SqlType}");
            TestDatabaseFactory.Execute(db, $"CREATE TEMP TABLE {Quote(table.Name)} ({string.Join(", ", columns)})");

            using var insert = db.CreateCommand();
            var parameters = table.Columns.Select((_, i) => "@p" + i);
            insert.CommandText = $"INSERT INTO temp.{Quote(table.Name)} VALUES ({string.Join(", ", parameters)})";
            foreach (var row in rows.Rows)
            {
                insert.Parameters.Clear();
                for (var i = 0; i < row.Length; i++)
                    insert.Parameters.AddWithValue("@p" + i, row[i] ?? DBNull.Value);
                insert.ExecuteNonQuery();
            }
        }

        private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    }
}

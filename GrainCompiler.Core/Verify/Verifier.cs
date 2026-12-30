using GrainCompiler.Core.Catalog;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Core.Verify
{
    public enum VerificationStatus
    {
        /// <summary>Na svakoj probanoj bazi upit je vratio isto što i orakl.</summary>
        Pass,

        /// <summary>Nađena je baza na kojoj se upit i orakl razlikuju.</summary>
        Counterexample,

        /// <summary>Upit se nije ni izvršio (npr. greška u generisanom SQL-u).</summary>
        Error
    }

    /// <param name="Data">Najmanja nađena baza (INSERT iskazi) na kojoj se rezultati razlikuju.</param>
    public sealed record Counterexample(string Data, ResultSet Expected, ResultSet Actual);

    public sealed record VerificationOutcome(
        VerificationStatus Status,
        int DatabasesChecked,
        Counterexample? Counterexample = null,
        string? Error = null);

    /// <summary>
    /// Proverava SQL upit prema oraklu na mnogo malih nasumičnih baza.
    ///
    /// Isti seed daje iste baze, pa se original i svi kandidati proveravaju na potpuno istim podacima.
    /// Kad se nađe razlika, baza se smanjuje (briše se red po red dok razlika ostaje), da bi kontraprimer
    /// bio dovoljno mali da ga čovek pročita.
    ///
    /// Ovo je testiranje, ne dokaz: prolaz znači "nije nađena greška", ne "greška ne postoji".
    /// </summary>
    public sealed class Verifier
    {
        private readonly TestDatabaseFactory _factory;
        private readonly IOracle _oracle;
        private readonly SchemaCatalog _catalog;
        private readonly int _databases;
        private readonly int _seed;
        private readonly QueryShape? _shape;

        public Verifier(TestDatabaseFactory factory, IOracle oracle, SchemaCatalog catalog, int databases = 200, int seed = 1,
                        QueryShape? shape = null)
        {
            _factory = factory;
            _oracle = oracle;
            _catalog = catalog;
            _databases = databases;
            _seed = seed;
            _shape = shape;
        }

        public VerificationOutcome Check(string sql)
        {
            var random = new Random(_seed);

            for (var i = 1; i <= _databases; i++)
            {
                // Naizmenično: krojena po upitu (brzo nađe grešku), pa potpuno nasumična (nađe ono čega se nismo setili).
                using var db = _shape is not null && i % 2 == 1
                    ? _factory.CreateShaped(random, _shape)
                    : _factory.CreateRandom(random);
                try
                {
                    if (!Differs(db, sql)) continue;

                    Shrink(db, sql);
                    var counterexample = new Counterexample(
                        _factory.Dump(db), _oracle.Expected(db), ResultSet.Run(db, sql));
                    return new VerificationOutcome(VerificationStatus.Counterexample, i, counterexample);
                }
                catch (SqliteException e)
                {
                    return new VerificationOutcome(VerificationStatus.Error, i, Error: e.Message);
                }
            }

            return new VerificationOutcome(VerificationStatus.Pass, _databases);
        }

        private bool Differs(SqliteConnection db, string sql) =>
            !_oracle.Expected(db).SameAs(ResultSet.Run(db, sql));

        /// <summary>
        /// Pohlepno smanjivanje: probaj da obrišeš svaki red; ako razlika ostane, red ostaje obrisan.
        /// SAVEPOINT omogućava da se brisanje poništi kad posle njega razlika nestane.
        /// </summary>
        private void Shrink(SqliteConnection db, string sql)
        {
            foreach (var table in _catalog.Tables.Values)
            {
                List<object?> rowids;
                try
                {
                    rowids = ResultSet.Run(db, $"SELECT rowid FROM \"{table.Name.Replace("\"", "\"\"")}\"")
                        .Rows.Select(r => r[0]).ToList();
                }
                catch (SqliteException)
                {
                    continue;   // WITHOUT ROWID tabela: ne smanjuje se
                }

                foreach (var rowid in rowids)
                {
                    TestDatabaseFactory.Execute(db, "SAVEPOINT shrink");
                    TestDatabaseFactory.Execute(db, $"DELETE FROM \"{table.Name.Replace("\"", "\"\"")}\" WHERE rowid = {rowid}");

                    if (Differs(db, sql))
                        TestDatabaseFactory.Execute(db, "RELEASE shrink");
                    else
                    {
                        TestDatabaseFactory.Execute(db, "ROLLBACK TO shrink");
                        TestDatabaseFactory.Execute(db, "RELEASE shrink");
                    }
                }
            }
        }
    }
}

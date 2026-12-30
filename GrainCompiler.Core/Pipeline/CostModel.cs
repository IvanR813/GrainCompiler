using System.Diagnostics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Core.Pipeline
{
    public sealed record CostChoice(CandidateCheck Candidate, string Method, IReadOnlyList<(string Strategy, double Cost)> Costs);

    /// <summary>
    /// Bira jeftiniju popravku, ali SAMO među onima koje su prošle proveru (§19): cena nikad ne sme da
    /// pobedi ispravnost. Dva načina merenja:
    ///  - prava baza ima dovoljno podataka → izmeri vreme (medijana od 3 izvršavanja, sa prekidom posle timeoutMs);
    ///  - baza je mala ili prazna → vreme ne znači ništa, pa se procenjuje iz EXPLAIN QUERY PLAN:
    ///    pun prolaz kroz tabelu (SCAN bez indeksa) i privremeno sortiranje (TEMP B-TREE) koštaju najviše.
    /// </summary>
    public static class CostModel
    {
        public const long RowsForTiming = 10_000;

        public static CostChoice? Choose(SqliteConnection db, IReadOnlyList<CandidateCheck> candidates, int timeoutMs = 2000)
        {
            var passing = candidates.Where(c => c.Outcome.Status == VerificationStatus.Pass).ToList();
            if (passing.Count == 0) return null;

            var timing = TotalRows(db) >= RowsForTiming;
            var costs = passing
                .Select(c => (c.Candidate.Strategy, Cost: timing ? MedianMilliseconds(db, c.Candidate.Sql, timeoutMs)
                                                                  : PlanCost(db, c.Candidate.Sql)))
                .ToList();

            var best = costs.Select((c, i) => (c.Cost, i)).Min().i;
            return new CostChoice(passing[best], timing ? "izmereno vreme (ms)" : "procena iz EXPLAIN QUERY PLAN", costs);
        }

        private static double PlanCost(SqliteConnection db, string sql)
        {
            double cost = 0;
            foreach (var row in ResultSet.Run(db, "EXPLAIN QUERY PLAN " + sql).Rows)
            {
                var detail = row[^1]?.ToString() ?? "";
                if (detail.StartsWith("SCAN") && !detail.Contains("USING")) cost += 10;   // ceo prolaz kroz tabelu
                else if (detail.Contains("TEMP B-TREE")) cost += 5;                       // sortiranje / DISTINCT
                else cost += 1;                                                           // pretraga po indeksu itd.
            }
            return cost;
        }

        private static double MedianMilliseconds(SqliteConnection db, string sql, int timeoutMs)
        {
            var times = new List<double>();
            for (var run = 0; run < 3; run++)
            {
                // sqlite3_interrupt prekida upit koji traje predugo; takav kandidat dobija beskonačnu cenu.
                using var timer = new Timer(_ => SQLitePCL.raw.sqlite3_interrupt(db.Handle), null, timeoutMs, Timeout.Infinite);
                var watch = Stopwatch.StartNew();
                try
                {
                    ResultSet.Run(db, sql);
                    times.Add(watch.Elapsed.TotalMilliseconds);
                }
                catch (SqliteException)
                {
                    return double.PositiveInfinity;
                }
            }
            times.Sort();
            return times[1];
        }

        private static long TotalRows(SqliteConnection db)
        {
            long total = 0;
            var tables = ResultSet.Run(db, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'").Rows;
            foreach (var table in tables)
                total += (long)ResultSet.Run(db, $"SELECT COUNT(*) FROM \"{table[0]!.ToString()!.Replace("\"", "\"\"")}\"").Rows[0][0]!;
            return total;
        }
    }
}

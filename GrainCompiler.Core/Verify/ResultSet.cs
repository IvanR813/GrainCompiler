using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Core.Verify
{
    /// <summary>
    /// Rezultat upita kao "vreća" (bag) redova: redosled redova nije bitan, ali broj ponavljanja jeste.
    /// SQL bez ORDER BY ne garantuje redosled, pa se dva rezultata porede posle sortiranja.
    /// </summary>
    public sealed class ResultSet
    {
        public required IReadOnlyList<object?[]> Rows { get; init; }

        public static ResultSet Run(SqliteConnection connection, string sql)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();

            var rows = new List<object?[]>();
            while (reader.Read())
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                    row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return new ResultSet { Rows = rows };
        }

        /// Isti redovi, isti broj puta, kolone po poziciji. Imena kolona se ne porede.
        public bool SameAs(ResultSet other) =>
            Canonical().SequenceEqual(other.Canonical());

        /// Svaki red pretvoren u jedan string, pa sortirano. Dva rezultata su ista ako su ove liste iste.
        private List<string> Canonical() =>
            Rows.Select(row => string.Join(" | ", row.Select(Canon)))
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

        /// <summary>
        /// Jedna vrednost kao tekst koji ne zavisi od tipa:
        /// - brojevi (long i double) se prikazuju isto, sa 12 značajnih cifara, jer SUM nad REAL kolonom
        ///   može da se razlikuje u poslednjoj cifri kad se sabira drugim redom;
        /// - NULL i tekst se jasno razlikuju ("NULL" nasuprot 'NULL').
        /// </summary>
        public static string Canon(object? value) => value switch
        {
            null => "NULL",
            long l => ((double)l).ToString("G12", CultureInfo.InvariantCulture),
            int i => ((double)i).ToString("G12", CultureInfo.InvariantCulture),
            double d => d.ToString("G12", CultureInfo.InvariantCulture),
            string s => "'" + s + "'",
            byte[] b => "x'" + Convert.ToHexString(b) + "'",
            _ => value.ToString() ?? "?"
        };

        public override string ToString()
        {
            if (Rows.Count == 0) return "(nema redova)";
            var text = new StringBuilder();
            foreach (var row in Canonical().Take(10))
                text.Append('(').Append(row).Append(") ");
            if (Rows.Count > 10) text.Append($"... još {Rows.Count - 10}");
            return text.ToString().TrimEnd();
        }
    }
}

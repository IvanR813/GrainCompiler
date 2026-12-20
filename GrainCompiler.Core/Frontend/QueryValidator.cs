using System;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Core.Frontend
{
    /// <summary>
    /// Pita SQLite da li upit uopšte važi (da li postoje sve tabele i kolone), bez izvršavanja.
    /// Poziva se TEK POSLE SqlFrontend.Parse, koji garantuje da je iskaz samo jedan.
    /// </summary>
    public static class QueryValidator
    {
        public static void EnsureValid(SqliteConnection connection, string sql)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "EXPLAIN " + sql;
            try
            {
                using var reader = cmd.ExecuteReader();
            }
            catch (SqliteException e)
            {
                throw new InvalidOperationException($"Upit nije ispravan za ovu bazu: {e.Message}", e);
            }
        }
    }
}
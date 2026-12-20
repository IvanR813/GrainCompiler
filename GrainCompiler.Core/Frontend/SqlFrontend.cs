using System;
using System.Collections.Generic;
using System.Text;
using SqlParser;
using SqlParser.Dialects;
using SqlParser.Ast;

namespace GrainCompiler.Core.Frontend
{
    public sealed class SqlFrontend
    {
        /// Tačno jedan iskaz. Ranije je .First() tiho odbacivao sve posle prvog
        /// ("SELECT ...; DROP ...") — isti tip greške kao problem 12.
        public Statement Parse(string sql)
        {
            var statements = new SqlQueryParser().Parse(sql, new SQLiteDialect()).ToList();

            if (statements.Count != 1)
                throw new NotSupportedException($"Očekivan je tačno jedan SQL iskaz, dobijeno: {statements.Count}.");

            return statements[0];
        }
    }
}
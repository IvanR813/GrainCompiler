using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GrainCompiler.Core.Ir;

namespace GrainCompiler.Core.Codegen
{
    /// <summary>
    /// Pretvara plan (RelNode) nazad u SQL tekst za SQLite. Svaka metoda piše jedan deo upita, pa ih
    /// popravke (Rewrite/) koriste kao kockice: From(...) za FROM deo, Expr(...) za uslov, itd.
    ///
    /// Pravilo: SqlWriter ne zaključuje ništa i ne menja značenje. On samo zapisuje ono što je u planu.
    /// </summary>
    public static class SqlWriter
    {
        /// Ceo upit: SELECT ... FROM ... [WHERE ...] [GROUP BY ...].
        public static string Query(RelNode plan)
        {
            var parts = PlanParts.Of(plan);
            var sql = new StringBuilder();

            sql.Append("SELECT ");
            sql.Append(string.Join(", ", parts.Project.Items.Select(Item)));
            sql.Append("\nFROM ").Append(From(parts.Joins));

            if (parts.Filter is not null)
                sql.Append("\nWHERE ").Append(Expr(parts.Filter.Predicate));

            if (parts.Aggregate is { GroupKeys.Count: > 0 } aggregate)
                sql.Append("\nGROUP BY ").Append(string.Join(", ", aggregate.GroupKeys.Select(Expr)));

            return sql.ToString();
        }

        /// FROM deo: "customer AS c\nJOIN orders AS o ON o.customer_id = c.id ...".
        public static string From(RelNode joins)
        {
            switch (joins)
            {
                case ScanNode scan:
                    return Table(scan);

                case JoinNode join:
                    if (join.Right is not ScanNode right)
                        throw new NotSupportedException("Desna strana JOIN-a mora biti tabela.");
                    var keyword = join.Kind == JoinKind.Inner ? "JOIN" : "LEFT JOIN";
                    return $"{From(join.Left)}\n{keyword} {Table(right)} ON {Expr(join.On)}";

                default:
                    throw new NotSupportedException($"{joins.GetType().Name} ne može biti u FROM delu.");
            }
        }

        public static string Table(ScanNode scan) =>
            scan.Alias is null ? Name(scan.TableName) : $"{Name(scan.TableName)} AS {Name(scan.Alias)}";

        /// Jedna stavka SELECT liste, sa aliasom ako ga je korisnik napisao.
        public static string Item(OutputItem item)
        {
            var text = item switch
            {
                ExprOutput e => Expr(e.Expr),
                AggregateOutput a => Aggregate(a.Aggregate),
                _ => throw new NotSupportedException(item.GetType().Name)
            };
            return WithAlias(text, item.Alias);
        }

        /// "c.id" + "id" ostaje "c.id", jer SQLite tu kolonu ionako zove id. Inače se dodaje AS.
        public static string WithAlias(string text, string? alias)
        {
            if (alias is null || text == Name(alias) || text.EndsWith("." + Name(alias), StringComparison.Ordinal))
                return text;
            return $"{text} AS {Name(alias)}";
        }

        public static string Expr(Expr expr)
        {
            switch (expr)
            {
                case ColumnRef column:
                    return Column(column);

                case Literal literal:
                    return literal.Sql ?? LiteralText(literal.Value);

                case Comparison comparison:
                    return $"{Expr(comparison.Left)} {comparison.Op} {Expr(comparison.Right)}";

                case Arithmetic arithmetic:
                    return $"({Operand(arithmetic.Left)} {arithmetic.Op} {Operand(arithmetic.Right)})";

                case OpaqueExpr opaqueExpr:
                    return opaqueExpr.Sql;

                case Conjunction conjunction:
                    return string.Join(" AND ", conjunction.Items.Select(Expr));

                case OpaquePredicate opaque:
                    // Zagrade uvek: "a = 1 AND (b = 2 OR c = 3)" ne sme da postane "a = 1 AND b = 2 OR c = 3".
                    return "(" + opaque.Sql + ")";

                default:
                    throw new NotSupportedException($"SqlWriter ne zna da zapiše {expr.GetType().Name}.");
            }
        }

        private static string Operand(Expr expr) => expr is OpaqueExpr ? $"({Expr(expr)})" : Expr(expr);

        public static string Column(ColumnRef column) =>
            column.Table is null ? Name(column.Column) : $"{Name(column.Table)}.{Name(column.Column)}";

        /// Agregat nad svojim argumentom iz plana: SUM(o.amount), COUNT(*), COUNT(DISTINCT o.id)...
        public static string Aggregate(AggregateExpr aggregate) =>
            AggregateOver(aggregate, aggregate.Argument is null ? null : Expr(aggregate.Argument));

        /// Isti agregat, ali nad nekim drugim tekstom umesto originalnog argumenta.
        /// Popravke ovo koriste kad je mera preimenovana (npr. SUM(m0) u podupitu).
        public static string AggregateOver(AggregateExpr aggregate, string? argument)
        {
            var name = aggregate.Kind switch
            {
                AggregateKind.Sum => "SUM",
                AggregateKind.CountStar or AggregateKind.CountExpr or AggregateKind.CountDistinct => "COUNT",
                AggregateKind.Avg or AggregateKind.AvgDistinct => "AVG",
                AggregateKind.Min => "MIN",
                AggregateKind.Max => "MAX",
                _ => throw new NotSupportedException(aggregate.Kind.ToString())
            };

            if (aggregate.Kind == AggregateKind.CountStar)
                return "COUNT(*)";

            var distinct = aggregate.Distinct ? "DISTINCT " : "";
            return $"{name}({distinct}{argument})";
        }

        // Ime ostaje golo ako je obično (slova, cifre, _) i nije rezervisana reč; inače ide pod navodnike.
        private static readonly Regex Plain = new("^[A-Za-z_][A-Za-z0-9_]*$");

        private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        {
            "all", "and", "as", "asc", "between", "by", "case", "check", "collate", "column", "constraint",
            "create", "cross", "default", "delete", "desc", "distinct", "drop", "else", "end", "except",
            "exists", "from", "full", "group", "having", "in", "index", "inner", "insert", "intersect",
            "into", "is", "join", "key", "left", "like", "limit", "natural", "not", "null", "offset", "on",
            "or", "order", "outer", "primary", "references", "right", "select", "set", "table", "then",
            "to", "union", "unique", "update", "using", "values", "when", "where", "with"
        };

        public static string Name(string identifier) =>
            Plain.IsMatch(identifier) && !Reserved.Contains(identifier)
                ? identifier
                : "\"" + identifier.Replace("\"", "\"\"") + "\"";

        private static string LiteralText(object value) => value switch
        {
            string s => "'" + s.Replace("'", "''") + "'",
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "NULL"
        };
    }
}

using System.Globalization;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;
using SqlParser;
using SqlParser.Ast;

namespace GrainCompiler.Core.Verify
{
    /// <summary>
    /// Računa TAČAN rezultat JEDNOG bloka, po definiciji iz plana (odeljak 4):
    ///
    ///   Uzmi redove posle FROM, JOIN i WHERE. U svakoj grupi svaki red tabele iz koje je mera
    ///   broji se JEDNOM.
    ///
    /// Namerno je napisan drugačije od popravki, da ne bi delio njihove greške (§13 specifikacije):
    ///  - FROM i WHERE ne piše SqlWriter, nego se uzimaju iz ORIGINALNOG AST-a parsera (ToSql());
    ///  - identitet reda je SQLite-ov rowid, a ne ključ iz kataloga koji koriste popravke;
    ///  - grupisanje, izbacivanje duplikata i agregacija rade se u C#-u, a ne u SQL-u.
    /// Od baze traži samo sirove redove spoja.
    /// </summary>
    public sealed class BlockOracle
    {
        private readonly string _from;
        private readonly string? _where;
        private readonly ProjectNode _project;
        private readonly bool _hasAggregate;
        private readonly List<ColumnRef> _groupKeys = [];
        private readonly List<AggregateExpr> _aggregates;
        private readonly QueryFacts _facts;
        private readonly Dictionary<string, bool> _hasRowid = new(StringComparer.OrdinalIgnoreCase);

        public BlockOracle(Statement statement, RelNode plan, SchemaCatalog catalog)
        {
            var select = (statement as Statement.Select)?.Query.Body as SetExpression.SelectExpression
                         ?? throw new NotSupportedException("Orakl radi samo za SELECT.");
            _from = select.Select.From![0].ToSql();
            _where = select.Select.Selection?.ToSql();

            var parts = PlanParts.Of(plan);
            _project = parts.Project;
            _hasAggregate = parts.Aggregate is not null;
            _aggregates = parts.Aggregate?.Aggregates.ToList() ?? [];
            _facts = QueryFacts.From(parts.Input, catalog);

            foreach (var key in parts.Aggregate?.GroupKeys ?? [])
            {
                var resolved = key is ColumnRef c ? _facts.Resolve(c) : null;
                _groupKeys.Add(resolved ?? throw new NotSupportedException("Orakl: GROUP BY mora biti po kolonama."));
            }
        }

        public ResultSet Expected(SqliteConnection db)
        {
            if (!_hasAggregate)
            {
                // Nema grupa ni mere: tačan rezultat su prosto redovi spoja.
                var plain = _project.Items.Select(i => i is ExprOutput e
                    ? RenderMeasure(e.Expr, [])
                    : throw new NotSupportedException("Orakl: agregat van AggregateNode-a."));
                return ResultSet.Run(db, $"SELECT {string.Join(", ", plain)} FROM {_from}"
                                         + (_where is null ? "" : $" WHERE {_where}"));
            }

            // 1) Sirovi redovi: [ključevi grupe..., za svaki agregat: identitet reda mere, vrednost mere]
            var columns = new List<string>();
            foreach (var key in _groupKeys)
                columns.Add(Render(key));

            var identityAt = new int[_aggregates.Count];
            var valueAt = new int[_aggregates.Count];
            for (var j = 0; j < _aggregates.Count; j++)
            {
                var aggregate = _aggregates[j];
                if (aggregate.Kind == AggregateKind.CountStar) { identityAt[j] = valueAt[j] = -1; continue; }

                // Red mere = po jedan red iz svake tabele čija se kolona pojavljuje u argumentu (S1).
                var tables = new List<string>();
                var value = RenderMeasure(aggregate.Argument!, tables);
                identityAt[j] = -1;
                if (tables.Count > 0)
                {
                    identityAt[j] = columns.Count;
                    columns.Add(tables.Count == 1
                        ? Identity(db, tables[0])
                        : "json_array(" + string.Join(", ", tables.Select(t => Identity(db, t))) + ")");
                }
                valueAt[j] = columns.Count;
                columns.Add(value);
            }

            var sql = $"SELECT {(columns.Count == 0 ? "1" : string.Join(", ", columns))} FROM {_from}"
                      + (_where is null ? "" : $" WHERE {_where}");
            var raw = ResultSet.Run(db, sql).Rows;

            // 2) Grupe. Bez GROUP BY postoji tačno jedna grupa, čak i kad nema nijednog reda.
            var groups = new Dictionary<string, List<object?[]>>();
            if (_groupKeys.Count == 0) groups[""] = [];
            foreach (var row in raw)
            {
                var groupId = string.Join(" | ", row.Take(_groupKeys.Count).Select(ResultSet.Canon));
                if (!groups.TryGetValue(groupId, out var list))
                    groups[groupId] = list = [];
                list.Add(row);
            }

            // 3) Za svaku grupu po jedan izlazni red, kolone redom kao u SELECT listi.
            var output = new List<object?[]>();
            foreach (var rows in groups.Values)
            {
                var result = new object?[_project.Items.Count];
                for (var i = 0; i < result.Length; i++)
                {
                    switch (_project.Items[i])
                    {
                        case ExprOutput { Expr: ColumnRef column }:
                            result[i] = rows[0][GroupIndexOf(column)];
                            break;
                        case AggregateOutput a:
                            var j = _aggregates.IndexOf(a.Aggregate);
                            result[i] = Aggregate(a.Aggregate, rows, identityAt[j], valueAt[j]);
                            break;
                        default:
                            throw new NotSupportedException("Orakl: SELECT stavka mora biti kolona iz GROUP BY ili agregat.");
                    }
                }
                output.Add(result);
            }

            return new ResultSet { Rows = output };
        }

        private static object? Aggregate(AggregateExpr aggregate, List<object?[]> rows, int identityAt, int valueAt)
        {
            if (aggregate.Kind == AggregateKind.CountStar)
                return (long)rows.Count;

            // Osetljivi agregati: svaki red mere JEDNOM - izbaci ponavljanja istog identiteta.
            IEnumerable<object?[]> measureRows = rows;
            if (identityAt >= 0 && AggregateSensitivity.IsDuplicationSensitive(aggregate.Kind, aggregate.Distinct))
                measureRows = rows.DistinctBy(r => ResultSet.Canon(r[identityAt]));

            var values = measureRows.Select(r => r[valueAt]).Where(v => v is not null).ToList();

            // DISTINCT u agregatu izbacuje iste VREDNOSTI (ne iste redove).
            if (aggregate.Distinct)
                values = values.DistinctBy(ResultSet.Canon).ToList();

            switch (aggregate.Kind)
            {
                case AggregateKind.CountExpr:
                case AggregateKind.CountDistinct:
                    return (long)values.Count;

                case AggregateKind.Sum:
                    if (values.Count == 0) return null;
                    if (values.All(v => v is long)) return values.Sum(v => (long)v!);
                    return values.Sum(ToNumber);   // SQLite: čim nešto nije ceo broj, rezultat je REAL

                case AggregateKind.Avg:
                case AggregateKind.AvgDistinct:
                    return values.Count == 0 ? null : values.Average(ToNumber);

                case AggregateKind.Min:
                    return values.Count == 0 ? null : values.Min(SqliteOrder.Instance);

                case AggregateKind.Max:
                    return values.Count == 0 ? null : values.Max(SqliteOrder.Instance);

                default:
                    throw new NotSupportedException(aggregate.Kind.ToString());
            }
        }

        private int GroupIndexOf(ColumnRef column)
        {
            var resolved = _facts.Resolve(column);
            for (var i = 0; i < _groupKeys.Count; i++)
            {
                if (resolved is not null &&
                    string.Equals(_groupKeys[i].Table, resolved.Table, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(_groupKeys[i].Column, resolved.Column, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            throw new NotSupportedException($"Orakl: kolona {column.Column} nije u GROUP BY.");
        }

        /// rowid ako ga tabela ima (obične tabele), inače sve kolone PK-a (WITHOUT ROWID tabele ga moraju imati).
        private string Identity(SqliteConnection db, string alias)
        {
            var table = _facts.Tables[alias];
            if (!_hasRowid.TryGetValue(table.Name, out var hasRowid))
            {
                try { ResultSet.Run(db, $"SELECT rowid FROM {Quote(table.Name)} LIMIT 0"); hasRowid = true; }
                catch (SqliteException) { hasRowid = false; }
                _hasRowid[table.Name] = hasRowid;
            }

            if (hasRowid) return $"{Quote(alias)}.rowid";
            var pk = table.PrimaryKey.Select(c => $"{Quote(alias)}.{Quote(c)}");
            return "json_array(" + string.Join(", ", pk) + ")";
        }

        /// Argument agregata kao SQL tekst sa razrešenim kolonama; usput skuplja tabele mere.
        private string RenderMeasure(Expr expr, List<string> tables)
        {
            switch (expr)
            {
                case ColumnRef c:
                    var resolved = _facts.Resolve(c) ?? throw new NotSupportedException($"Orakl: kolona {c.Column}?");
                    if (!tables.Contains(resolved.Table!, StringComparer.OrdinalIgnoreCase)) tables.Add(resolved.Table!);
                    return Render(resolved);
                case Literal l:
                    return l.Sql ?? Convert.ToString(l.Value, CultureInfo.InvariantCulture)!;
                case Arithmetic a:
                    return $"({RenderMeasure(a.Left, tables)} {a.Op} {RenderMeasure(a.Right, tables)})";
                case OpaqueExpr o:
                    foreach (var c in o.Columns) RenderMeasure(c, tables);   // samo da bi se skupile tabele
                    return $"({o.Sql})";
                default:
                    throw new NotSupportedException($"Orakl: argument {expr.GetType().Name}");
            }
        }

        private static string Render(ColumnRef c) => $"{Quote(c.Table!)}.{Quote(c.Column)}";

        private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

        // Kako SQLite pretvara vrednost u broj za SUM/AVG: tekst koji nije broj postaje 0.
        private static double ToNumber(object? value) => value switch
        {
            long l => l,
            double d => d,
            string s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : 0,
            _ => 0
        };

        /// Redosled vrednosti kao u SQLite-u: brojevi < tekst < blob; tekst se poredi bajt po bajt (BINARY).
        private sealed class SqliteOrder : IComparer<object?>
        {
            public static readonly SqliteOrder Instance = new();

            public int Compare(object? x, object? y)
            {
                var (rx, ry) = (Rank(x), Rank(y));
                if (rx != ry) return rx.CompareTo(ry);
                return x switch
                {
                    long or double => ToNumber(x).CompareTo(ToNumber(y)),
                    string s => string.CompareOrdinal(s, (string)y!),
                    byte[] b => Convert.ToHexString(b).CompareTo(Convert.ToHexString((byte[])y!)),
                    _ => 0
                };
            }

            private static int Rank(object? v) => v switch { long or double => 1, string => 2, _ => 3 };
        }
    }
}

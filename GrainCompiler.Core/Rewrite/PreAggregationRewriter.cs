using System.Text;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;

namespace GrainCompiler.Core.Rewrite
{
    /// <summary>
    /// Popravka "pre-agregacija": svaka grana se sabere po ključu spajanja PRE nego što se spoji sa centrom.
    ///
    ///   SELECT c.id, SUM(o.s0), SUM(p.s1)
    ///   FROM customer AS c
    ///   JOIN (SELECT o.customer_id AS j0, SUM(o.amount) AS s0 FROM orders AS o GROUP BY o.customer_id) AS o ON o.j0 = c.id
    ///   JOIN (SELECT p.customer_id AS j0, SUM(p.amount) AS s1 FROM payments AS p GROUP BY p.customer_id) AS p ON p.j0 = c.id
    ///   GROUP BY c.id
    ///
    /// Važi samo za oblik ZVEZDE, i sve to se proverava pre pisanja:
    ///  1. postoji centralna tabela C; svi ključevi grupe su iz C;
    ///  2. svaki uslov dira jednu tabelu, ili je tačna jednakost između C i jedne grane;
    ///  3. za svaku granu T, kolone iz C u njenim jednakostima sadrže ključ od C
    ///     (svaki red grane pripada najviše jednom redu centra — inače bi se zbir grane delio na više redova);
    ///  4. agregat nad granom mora moći da se složi iz delova: SUM, COUNT, AVG, MIN, MAX (ne DISTINCT varijante).
    ///
    /// Dve ispravke u odnosu na primer iz §18 specifikacije (P6):
    ///  - JOIN, a ne LEFT JOIN: original je INNER, pa red centra bez para u grani ne sme da se pojavi;
    ///  - spoljni GROUP BY sa SUM preko međuzbirova: ključ grupe ne mora biti ključ centra (npr. c.name).
    /// </summary>
    public sealed class PreAggregationRewriter : IRewriter
    {
        public string Name => "pre-agregacija";

        public RewriteResult Rewrite(RewriteContext context)
        {
            if (!context.Verdicts.Any(v => v.Kind == VerdictKind.FanOut))
                return RewriteResult.NotApplicable(Name, "nijedan agregat nema fan-out");
            if (context.GroupKeys is not { } groupKeys)
                return RewriteResult.NotApplicable(Name, "GROUP BY sadrži nešto što nije kolona");
            if (HasLeftJoin(context.Parts.Joins))
                return RewriteResult.NotApplicable(Name, "upit ima LEFT JOIN (WHERE nad granom bi promenio značenje)");

            // Uslov 1: kandidati za centar.
            var centers = groupKeys.Count > 0
                ? groupKeys.Select(k => k.Table!).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : context.Facts.Tables.Keys.ToList();
            if (centers.Count != 1 && groupKeys.Count > 0)
                return RewriteResult.NotApplicable(Name, "ključevi grupe su iz više tabela, pa nema jednog centra");

            string? lastReason = null;
            foreach (var center in centers)
            {
                var result = TryWithCenter(context, center);
                if (result.Candidate is not null) return result;
                lastReason = result.NotApplicableReason;
            }
            return RewriteResult.NotApplicable(Name, lastReason ?? "nema pogodnog centra");
        }

        private RewriteResult TryWithCenter(RewriteContext context, string center)
        {
            var facts = context.Facts;

            // Uslov 2: svaki uslov (konjunkt) razvrstaj po tabelama koje dira.
            var local = facts.Tables.Keys.ToDictionary(a => a, _ => new List<Expr>(), StringComparer.OrdinalIgnoreCase);
            var outerWhere = new List<Expr>();   // uslovi nad centrom i uslovi bez kolona
            var edges = facts.Tables.Keys.ToDictionary(a => a, _ => new List<(ColumnRef Center, ColumnRef Branch)>(),
                                                      StringComparer.OrdinalIgnoreCase);

            foreach (var conjunct in Conjuncts(context.Parts))
            {
                var tables = TablesOf(conjunct, facts);
                if (tables is null)
                    return No($"kolona u uslovu {SqlWriter.Expr(conjunct)} ne može da se razreši");

                if (tables.Count == 0 || (tables.Count == 1 && RewriteContext.Same(tables[0], center)))
                    outerWhere.Add(conjunct);
                else if (tables.Count == 1)
                    local[tables[0]].Add(conjunct);
                else if (tables.Count == 2 && tables.Any(t => RewriteContext.Same(t, center))
                         && AsExactEquality(conjunct, facts) is { } pair)
                {
                    var (centerColumn, branchColumn) = RewriteContext.Same(pair.Left.Table!, center)
                        ? (pair.Left, pair.Right)
                        : (pair.Right, pair.Left);
                    edges[branchColumn.Table!].Add((centerColumn, branchColumn));
                }
                else
                    return No($"uslov {SqlWriter.Expr(conjunct)} povezuje tabele mimo centra '{center}'");
            }

            var branches = facts.Tables.Keys.Where(a => !RewriteContext.Same(a, center)).ToList();
            if (branches.Count == 0)
                return No("upit ima samo jednu tabelu");

            // Uslov 3: svaki red grane pripada najviše jednom redu centra.
            var centerTable = facts.Tables[center];
            foreach (var branch in branches)
            {
                if (edges[branch].Count == 0)
                    return No($"tabela '{branch}' nije spojena sa centrom '{center}' jednakošću");
                var centerColumns = edges[branch].Select(e => e.Center.Column);
                if (!centerTable.IsUniqueOn(centerColumns))
                    return No($"spoj '{branch}' sa '{center}' ne ide preko ključa tabele '{center}'");
            }

            // Uslov 4 i pisanje agregata: unutrašnji deo (u grani) i spoljni deo (preko međuzbirova).
            var aggregates = context.Aggregate.Aggregates;
            var inner = branches.ToDictionary(b => b, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
            var outer = new string[aggregates.Count];

            for (var j = 0; j < aggregates.Count; j++)
            {
                var aggregate = aggregates[j];
                var verdict = context.VerdictFor(aggregate);
                if (verdict.Kind == VerdictKind.Unknown || verdict.MeasureExpr is not { } measure
                    || verdict.MeasureTables is not [var table])
                    return No($"{SqlWriter.Aggregate(aggregate)}: mera nije iz tačno jedne tabele");

                var column = SqlWriter.Expr(measure);
                if (RewriteContext.Same(table, center))
                {
                    // Posle pre-agregacije svaki red centra je u rezultatu tačno jednom, pa agregat nad
                    // kolonom centra ostaje kakav je (i DISTINCT, i MIN, i sve ostalo).
                    outer[j] = SqlWriter.AggregateOver(aggregate, column);
                    continue;
                }

                var alias = SqlWriter.Name(table);
                switch (aggregate.Kind)
                {
                    case AggregateKind.Sum when !aggregate.Distinct:
                        inner[table].Add($"SUM({column}) AS s{j}");
                        outer[j] = $"SUM({alias}.s{j})";
                        break;
                    case AggregateKind.CountExpr:
                        inner[table].Add($"COUNT({column}) AS s{j}");
                        outer[j] = $"COALESCE(SUM({alias}.s{j}), 0)";   // COUNT nikad nije NULL
                        break;
                    case AggregateKind.Avg:
                        inner[table].Add($"SUM({column}) AS s{j}");
                        inner[table].Add($"COUNT({column}) AS n{j}");
                        outer[j] = $"CAST(SUM({alias}.s{j}) AS REAL) / SUM({alias}.n{j})";
                        break;
                    case AggregateKind.Min:
                    case AggregateKind.Max:
                        var f = aggregate.Kind == AggregateKind.Min ? "MIN" : "MAX";
                        inner[table].Add($"{f}({column}) AS s{j}");
                        outer[j] = $"{f}({alias}.s{j})";
                        break;
                    default:
                        return No($"{SqlWriter.Aggregate(aggregate)} nad granom ne može da se složi iz međuzbirova");
                }
            }

            // ---- pisanje
            var sql = new StringBuilder();
            var items = new List<string>();
            foreach (var item in context.Parts.Project.Items)
            {
                string text;
                if (item is AggregateOutput a)
                    text = outer[IndexOf(aggregates, a.Aggregate)];
                else if (item is ExprOutput { Expr: ColumnRef column } && context.GroupIndexOf(column) >= 0)
                    text = SqlWriter.Column(context.GroupKeys![context.GroupIndexOf(column)]);
                else
                    return No("SELECT stavka nije ni ključ grupe ni agregat");
                items.Add(item.Alias is null ? text : $"{text} AS {SqlWriter.Name(item.Alias)}");
            }

            sql.Append("SELECT ").Append(string.Join(", ", items));
            sql.Append($"\nFROM {SqlWriter.Name(centerTable.Name)} AS {SqlWriter.Name(center)}");

            foreach (var branch in branches)
            {
                var b = SqlWriter.Name(branch);
                var joinColumns = edges[branch].Select(e => SqlWriter.Column(e.Branch)).ToList();
                var selectList = joinColumns.Select((c, i) => $"{c} AS j{i}").Concat(inner[branch]);

                sql.Append($"\nJOIN (SELECT {string.Join(", ", selectList)}");
                sql.Append($" FROM {SqlWriter.Name(facts.Tables[branch].Name)} AS {b}");
                if (local[branch].Count > 0)
                    sql.Append(" WHERE ").Append(string.Join(" AND ", local[branch].Select(SqlWriter.Expr)));
                sql.Append($" GROUP BY {string.Join(", ", joinColumns)}) AS {b}");

                var on = edges[branch].Select((e, i) => $"{b}.j{i} = {SqlWriter.Column(e.Center)}");
                sql.Append(" ON ").Append(string.Join(" AND ", on));
            }

            if (outerWhere.Count > 0)
                sql.Append("\nWHERE ").Append(string.Join(" AND ", outerWhere.Select(SqlWriter.Expr)));
            if (context.GroupKeys!.Count > 0)
                sql.Append("\nGROUP BY ").Append(string.Join(", ", context.GroupKeys.Select(SqlWriter.Column)));

            return new RewriteResult(Name, new RewriteCandidate(Name, sql.ToString(),
                $"grane {string.Join(", ", branches)} sabrane po ključu spajanja pre spajanja sa '{center}'"), null);

            RewriteResult No(string reason) => RewriteResult.NotApplicable(Name, reason);
        }

        private static bool HasLeftJoin(RelNode node) =>
            node is JoinNode join && (join.Kind == JoinKind.Left || HasLeftJoin(join.Left));

        /// Svi uslovi iz ON i WHERE kao ravna lista (AND se rastavlja).
        private static List<Expr> Conjuncts(PlanParts parts)
        {
            var result = new List<Expr>();
            CollectJoins(parts.Joins, result);
            if (parts.Filter is not null) Flatten(parts.Filter.Predicate, result);
            return result;

            static void CollectJoins(RelNode node, List<Expr> into)
            {
                if (node is not JoinNode join) return;
                CollectJoins(join.Left, into);
                Flatten(join.On, into);
            }

            static void Flatten(Expr expr, List<Expr> into)
            {
                if (expr is Conjunction and)
                    foreach (var item in and.Items) Flatten(item, into);
                else
                    into.Add(expr);
            }
        }

        /// Aliasi tabela koje uslov pominje; null ako neka kolona ne može da se razreši.
        private static List<string>? TablesOf(Expr conjunct, QueryFacts facts)
        {
            var columns = conjunct switch
            {
                Comparison c => new[] { c.Left, c.Right }.OfType<ColumnRef>().ToList(),
                OpaquePredicate o => o.Columns.ToList(),
                _ => []
            };

            var tables = new List<string>();
            foreach (var column in columns)
            {
                var resolved = facts.Resolve(column);
                if (resolved is null) return null;
                if (!tables.Contains(resolved.Table!, StringComparer.OrdinalIgnoreCase)) tables.Add(resolved.Table!);
            }
            return tables;
        }

        /// Jednakost dve kolone koja stvarno znači "ista vrednost" (QueryFacts je već proverio tip i kolaciju).
        private static (ColumnRef Left, ColumnRef Right)? AsExactEquality(Expr conjunct, QueryFacts facts)
        {
            if (conjunct is not Comparison { Op: "=", Left: ColumnRef l, Right: ColumnRef r }) return null;
            var (left, right) = (facts.Resolve(l), facts.Resolve(r));
            if (left is null || right is null) return null;

            foreach (var (a, b) in facts.Equalities)
            {
                if ((SameColumn(a, left) && SameColumn(b, right)) || (SameColumn(a, right) && SameColumn(b, left)))
                    return (left, right);
            }
            return null;
        }

        private static bool SameColumn(ColumnRef a, ColumnRef b) =>
            RewriteContext.Same(a.Table!, b.Table!) && RewriteContext.Same(a.Column, b.Column);

        private static int IndexOf(IReadOnlyList<AggregateExpr> list, AggregateExpr item)
        {
            for (var i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], item)) return i;
            return -1;
        }
    }
}

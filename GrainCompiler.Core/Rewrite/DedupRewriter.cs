using System.Text;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;

namespace GrainCompiler.Core.Rewrite
{
    /// <summary>
    /// Popravka "izbaci duplikate po ključu": doslovan zapis definicije tačnog rezultata u SQL-u.
    ///
    ///   WITH gc_base AS (SELECT ključevi grupe, ključ mere, mera FROM ...original... WHERE ...original...),
    ///        gc_a0   AS (SELECT g, SUM(m) FROM (SELECT DISTINCT g, k, m FROM gc_base) GROUP BY g),
    ///        ...
    ///   SELECT ... FROM gc_groups JOIN gc_a0 ON ... JOIN gc_a1 ON ...
    ///
    /// Prefiks gc_ postoji da se imena ne bi poklopila sa korisnikovim tabelama i WITH delovima: da se
    /// zove samo "base", upit nad tabelom "base" bi čitao sam sebe.
    ///
    /// Radi za svaki upit iz V1 fragmenta, bez uslova o obliku spajanja. Cena: base se računa ceo,
    /// pa je obično sporija od pre-agregacije.
    /// </summary>
    public sealed class DedupRewriter : IRewriter
    {
        public string Name => "izbacivanje duplikata po ključu";

        public RewriteResult Rewrite(RewriteContext context)
        {
            if (!context.Verdicts.Any(v => v.Kind == VerdictKind.FanOut))
                return RewriteResult.NotApplicable(Name, "nijedan agregat nema fan-out");
            if (context.GroupKeys is not { } groupKeys)
                return RewriteResult.NotApplicable(Name, "GROUP BY sadrži nešto što nije kolona");

            var aggregates = context.Aggregate.Aggregates;
            var g = Enumerable.Range(0, groupKeys.Count).Select(i => $"g{i}").ToList();

            // ---- base: sirovi redovi spoja, sa preimenovanim kolonama g0.., k0_0.., m0..
            var baseColumns = new List<string>();
            for (var i = 0; i < groupKeys.Count; i++)
                baseColumns.Add($"{SqlWriter.Column(groupKeys[i])} AS {g[i]}");

            var identity = new Dictionary<int, List<string>>();   // agregat j → imena kolona ključa mere
            for (var j = 0; j < aggregates.Count; j++)
            {
                var verdict = context.VerdictFor(aggregates[j]);
                if (aggregates[j].Kind == AggregateKind.CountStar) continue;

                if (verdict.MeasureExpr is not { } measure || verdict.MeasureTables is not { } tables)
                    return RewriteResult.NotApplicable(Name, $"{SqlWriter.Aggregate(aggregates[j])}: mera nije poznata");
                baseColumns.Add($"{SqlWriter.Expr(measure)} AS m{j}");

                // Bezbedan agregat se računa kao u originalu, ali samo ako dokaz ne zavisi od pretpostavke.
                if (verdict.Kind != VerdictKind.FanOut && !verdict.Assumptions.Any()) continue;

                // Identitet reda mere = ključevi SVIH tabela mere (S1: za i.qty * p.price to su ključ od i i ključ od p).
                identity[j] = [];
                foreach (var table in tables)
                {
                    if (context.IdentityColumns(table) is not { } keyColumns)
                        return RewriteResult.NotApplicable(Name, $"'{table}' nema ključ, pa se isti red ne može prepoznati");
                    foreach (var keyColumn in keyColumns)
                    {
                        var name = $"k{j}_{identity[j].Count}";
                        baseColumns.Add($"{SqlWriter.Name(table)}.{SqlWriter.Name(keyColumn)} AS {name}");
                        identity[j].Add(name);
                    }
                }
            }

            var sql = new StringBuilder();
            sql.Append("WITH gc_base AS (\n  SELECT ");
            sql.Append(baseColumns.Count == 0 ? "1 AS one" : string.Join(", ", baseColumns));
            sql.Append("\n  FROM ").Append(SqlWriter.From(context.Parts.Joins).Replace("\n", "\n  "));
            if (context.Parts.Filter is { } filter)
                sql.Append("\n  WHERE ").Append(SqlWriter.Expr(filter.Predicate));
            sql.Append("\n)");

            // ---- jedan CTE po agregatu
            var groupList = string.Join(", ", g);
            var groupPrefix = g.Count == 0 ? "" : groupList + ", ";
            var groupBy = g.Count == 0 ? "" : $" GROUP BY {groupList}";

            for (var j = 0; j < aggregates.Count; j++)
            {
                var call = SqlWriter.AggregateOver(aggregates[j], $"m{j}");
                var source = identity.TryGetValue(j, out var keys)
                    ? $"(SELECT DISTINCT {string.Join(", ", g.Concat(keys).Append($"m{j}"))} FROM gc_base)"   // svaki red mere jednom
                    : "gc_base";                                                                   // nema fan-out-a: kao original
                sql.Append($",\ngc_a{j} AS (SELECT {groupPrefix}{call} AS v FROM {source}{groupBy})");
            }

            // ---- spoj: jedna vrsta po grupi
            var items = new List<string>();
            foreach (var item in context.Parts.Project.Items)
            {
                string text;
                if (item is AggregateOutput a)
                    text = $"gc_a{IndexOf(aggregates, a.Aggregate)}.v";
                else if (item is ExprOutput { Expr: ColumnRef column } && context.GroupIndexOf(column) is var index and >= 0)
                    text = $"gc_groups.{g[index]}";
                else
                    return RewriteResult.NotApplicable(Name, "SELECT stavka nije ni ključ grupe ni agregat");

                items.Add(SqlWriter.WithAlias(text, item.Alias));
            }

            if (g.Count == 0)
            {
                // Bez GROUP BY svaki a_j ima tačno jedan red, pa je njihov CROSS JOIN tačno jedan red.
                sql.Append($"\nSELECT {string.Join(", ", items)}\nFROM ");
                sql.Append(string.Join(" CROSS JOIN ", Enumerable.Range(0, aggregates.Count).Select(j => $"gc_a{j}")));
            }
            else
            {
                sql.Append($",\ngc_groups AS (SELECT DISTINCT {groupList} FROM gc_base)");
                sql.Append($"\nSELECT {string.Join(", ", items)}\nFROM gc_groups");
                for (var j = 0; j < aggregates.Count; j++)
                {
                    // IS umesto =: ključ grupe može biti NULL, a NULL = NULL nije tačno.
                    var on = string.Join(" AND ", g.Select(x => $"gc_a{j}.{x} IS gc_groups.{x}"));
                    sql.Append($"\nJOIN gc_a{j} ON {on}");
                }
            }

            var fixedOnes = identity.Keys.Select(j => SqlWriter.Aggregate(aggregates[j]));
            return new RewriteResult(Name, new RewriteCandidate(Name, sql.ToString(),
                $"svaki red mere broji se jednom po ključu: {string.Join(", ", fixedOnes)}"), null);
        }

        private static int IndexOf(IReadOnlyList<AggregateExpr> list, AggregateExpr item)
        {
            for (var i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], item)) return i;
            return -1;
        }
    }
}

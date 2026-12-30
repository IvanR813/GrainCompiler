using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;

namespace GrainCompiler.Core.Rewrite
{
    /// <summary>
    /// Zajednički alati za popravke koje premeštaju uslove: rastavljanje ON/WHERE na konjunkte i
    /// pitanje "koje tabele pominje ovaj uslov". (PreAggregationRewriter ima svoje privatne kopije
    /// istih metoda; kad uvedeš ovaj fajl, prebaci i njega na ove.)
    /// </summary>
    public static class Conjuncts
    {
        /// Spoj kao lista: prva tabela, pa za svaki JOIN njegova tabela, vrsta i uslovi iz ON.
        public static List<(ScanNode Table, JoinKind Kind, List<Expr> On)> Flatten(RelNode joins)
        {
            var list = new List<(ScanNode, JoinKind, List<Expr>)>();
            Walk(joins);
            return list;

            void Walk(RelNode node)
            {
                switch (node)
                {
                    case ScanNode scan:
                        list.Add((scan, JoinKind.Inner, []));
                        break;
                    case JoinNode join:
                        Walk(join.Left);
                        list.Add(((ScanNode)join.Right, join.Kind, Split(join.On)));
                        break;
                }
            }
        }

        public static List<Expr> Split(Expr predicate)
        {
            var result = new List<Expr>();
            Add(predicate);
            return result;

            void Add(Expr e)
            {
                if (e is Conjunction and) foreach (var item in and.Items) Add(item);
                else result.Add(e);
            }
        }

        public static Expr? Join(IReadOnlyList<Expr> conjuncts) => conjuncts.Count switch
        {
            0 => null,
            1 => conjuncts[0],
            _ => new Conjunction { Items = conjuncts.ToList() }
        };

        /// Razrešene kolone koje uslov pominje; null ako neka ne može da se razreši.
        public static List<ColumnRef>? ColumnsOf(Expr conjunct, QueryFacts facts)
        {
            var raw = new List<ColumnRef>();
            Collect(conjunct);
            var resolved = raw.Select(facts.Resolve).ToList();
            return resolved.Any(c => c is null) ? null : resolved.Cast<ColumnRef>().ToList();

            void Collect(Expr e)
            {
                switch (e)
                {
                    case ColumnRef c: raw.Add(c); break;
                    case Comparison c: Collect(c.Left); Collect(c.Right); break;
                    case Arithmetic a: Collect(a.Left); Collect(a.Right); break;
                    case Conjunction a: foreach (var i in a.Items) Collect(i); break;
                    case OpaquePredicate o: raw.AddRange(o.Columns); break;
                    case OpaqueExpr o: raw.AddRange(o.Columns); break;
                }
            }
        }

        public static HashSet<string>? TablesOf(Expr conjunct, QueryFacts facts) =>
            ColumnsOf(conjunct, facts)?.Select(c => c.Table!).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

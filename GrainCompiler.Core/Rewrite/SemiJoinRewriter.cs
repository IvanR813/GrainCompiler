using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;

namespace GrainCompiler.Core.Rewrite
{
    /// <summary>
    /// Popravka "EXISTS" (§9, klasa D). Tabela iz koje se ništa ne sabira, ne grupiše i ne prikazuje služi
    /// samo kao uslov "postoji bar jedan par". Takva tabela se izbacuje iz spoja, a njeni uslovi postaju
    ///
    ///     WHERE EXISTS (SELECT 1 FROM payments AS p WHERE p.customer_id = c.id)
    ///
    /// EXISTS ne može da umnoži redove. Posle izbacivanja se presude računaju PONOVO nad smanjenim planom
    /// (istim HazardDetector-om): kandidat postoji samo ako u smanjenom planu više nema fan-out-a.
    /// Tako je ispravnost posledica već postojećeg pravila, a ne nove logike.
    /// </summary>
    public sealed class SemiJoinRewriter : IRewriter
    {
        public string Name => "EXISTS umesto spoja";

        public RewriteResult Rewrite(RewriteContext context)
        {
            if (!context.Verdicts.Any(v => v.Kind == VerdictKind.FanOut))
                return No("nijedan agregat nema fan-out");
            if (context.GroupKeys is null)
                return No("GROUP BY sadrži nešto što nije kolona");
            // Bez poznate mere ne znamo ni koje tabele agregat koristi, pa ne smemo nijednu da izbacimo.
            if (context.Verdicts.FirstOrDefault(v => v.Kind == VerdictKind.Unknown) is { } unknown)
                return No($"{SqlWriter.Aggregate(unknown.Aggregate)}: mera nije poznata");

            var joins = Conjuncts.Flatten(context.Parts.Joins);

            // Tabele koje se koriste: mere, ključevi grupe, i sve LEFT JOIN tabele (njih ne diramo).
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var verdict in context.Verdicts)
                foreach (var table in verdict.MeasureTables ?? [])
                    used.Add(table);
            foreach (var key in context.GroupKeys) used.Add(key.Table!);
            foreach (var (table, kind, _) in joins)
                if (kind == JoinKind.Left) used.Add(table.Alias ?? table.TableName);

            var removable = joins.Select(j => j.Table.Alias ?? j.Table.TableName)
                                 .Where(a => !used.Contains(a)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (removable.Count == 0)
                return No("svaka tabela daje meru, ključ grupe ili je u LEFT JOIN-u");
            if (removable.Count == joins.Count)
                return No("ne može se izbaciti svaka tabela");

            // Prvo se probaju samo tabele koje umnožavaju redove: ostale ne smetaju, a često baš one povezuju spoj.
            var multiplying = context.Verdicts.SelectMany(v => v.MultipliedBy).Where(removable.Contains)
                                     .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (multiplying.Count > 0 && multiplying.Count < removable.Count && TryRemove(context, multiplying) is { Candidate: not null } smaller)
                return smaller;
            return TryRemove(context, removable);

            RewriteResult No(string reason) => RewriteResult.NotApplicable(Name, reason);
        }

        private RewriteResult TryRemove(RewriteContext context, HashSet<string> removable)
        {
            var facts = context.Facts;
            var joins = Conjuncts.Flatten(context.Parts.Joins);
            var where = context.Parts.Filter is null ? [] : Conjuncts.Split(context.Parts.Filter.Predicate);

            // Uslovi koji pominju izbačene tabele idu u EXISTS; ostali ostaju gde su bili.
            var moved = new List<Expr>();
            var keptJoins = new List<(ScanNode Table, JoinKind Kind, List<Expr> On)>();
            foreach (var (table, kind, on) in joins)
            {
                var alias = table.Alias ?? table.TableName;
                var stay = new List<Expr>();
                foreach (var conjunct in on)
                {
                    var tables = Conjuncts.TablesOf(conjunct, facts);
                    if (tables is null) return No($"kolona u {SqlWriter.Expr(conjunct)} ne može da se razreši");
                    if (tables.Overlaps(removable))
                    {
                        if (kind == JoinKind.Left) return No("izbačena tabela se pominje u ON uslovu LEFT JOIN-a");
                        moved.Add(conjunct);
                    }
                    else stay.Add(conjunct);
                }

                if (!removable.Contains(alias)) keptJoins.Add((table, kind, stay));
                else if (stay.Count > 0) where = [.. where, .. stay];   // INNER: ON i WHERE su isto
            }

            // Ako je izbačena prva tabela, nova prva tabela nema ON: njeni preostali uslovi idu u WHERE.
            // (Ovu grešku je našao nasumični test: bez ovoga se "t2.id = 2" tiho gubio.)
            if (keptJoins[0].Kind == JoinKind.Left)
                return No("posle izbacivanja bi LEFT JOIN tabela postala prva");
            where = [.. where, .. keptJoins[0].On];

            var keptWhere = new List<Expr>();
            foreach (var conjunct in where)
            {
                var tables = Conjuncts.TablesOf(conjunct, facts);
                if (tables is null) return No($"kolona u {SqlWriter.Expr(conjunct)} ne može da se razreši");
                if (tables.Overlaps(removable)) moved.Add(conjunct);
                else keptWhere.Add(conjunct);
            }

            // Ako je izbačena tabela bila jedina veza između preostalih, ostao bi Dekartov proizvod: tačan, ali prespor.
            var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { keptJoins[0].Table.Alias ?? keptJoins[0].Table.TableName };
            var links = keptJoins.SelectMany(j => j.On).Concat(keptWhere).Select(c => Conjuncts.TablesOf(c, facts)!).ToList();
            while (links.FirstOrDefault(l => l.Overlaps(connected) && !l.IsSubsetOf(connected)) is { } link) connected.UnionWith(link);
            if (connected.Count < keptJoins.Count)
                return No($"bez tabela {string.Join(", ", removable)} ostale tabele nisu povezane, pa bi nastao Dekartov proizvod");

            // Jedan EXISTS za sve izbačene tabele (one mogu biti spojene i međusobno).
            var removedScans = joins.Where(j => removable.Contains(j.Table.Alias ?? j.Table.TableName))
                                    .Select(j => SqlWriter.Table(j.Table));
            var existsSql = $"EXISTS (SELECT 1 FROM {string.Join(", ", removedScans)}" +
                            (moved.Count > 0 ? $" WHERE {string.Join(" AND ", moved.Select(SqlWriter.Expr))})" : ")");
            var outerColumns = moved.SelectMany(m => Conjuncts.ColumnsOf(m, facts)!)
                                    .Where(c => !removable.Contains(c.Table!)).ToList();
            keptWhere.Add(new OpaquePredicate { Sql = existsSql, Columns = outerColumns });

            // Novi plan istog oblika: Project → Aggregate → Filter → Join...
            RelNode plan = keptJoins[0].Table;
            foreach (var (table, kind, on) in keptJoins.Skip(1))
            {
                plan = new JoinNode
                {
                    Left = plan,
                    Right = table,
                    Kind = kind,
                    On = Conjuncts.Join(on) ?? new OpaquePredicate { Sql = "1 = 1" }
                };
            }
            plan = new FilterNode { Input = plan, Predicate = Conjuncts.Join(keptWhere)! };
            var aggregate = new AggregateNode
            {
                Input = plan,
                GroupKeys = context.Aggregate.GroupKeys,
                Aggregates = context.Aggregate.Aggregates
            };
            var reduced = new ProjectNode { Input = aggregate, Items = context.Parts.Project.Items };

            // Isti detektor, nad smanjenim planom.
            var newVerdicts = new HazardDetector().Detect(reduced, context.Catalog);
            if (newVerdicts.Any(v => v.Assumptions.Any()))
                return No("popravka bi zavisila od ključa koji baza ne garantuje");
            var stillFanOut = newVerdicts.Where(v => v.Kind == VerdictKind.FanOut).ToList();
            if (stillFanOut.Count > 0)
                return No($"i bez tabela {string.Join(", ", removable)} ostaje fan-out ({stillFanOut[0].Explanation})");

            return new RewriteResult(Name, new RewriteCandidate(Name, SqlWriter.Query(reduced),
                $"tabele {string.Join(", ", removable)} služe samo kao uslov postojanja"), null);

            RewriteResult No(string reason) => RewriteResult.NotApplicable(Name, reason);
        }
    }
}

using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Semantics;

namespace GrainCompiler.Core.Rewrite
{
    /// <summary>
    /// Pravi kandidate za CEO upit. Popravke (IRewriter) i dalje znaju samo za jedan blok, pa ova klasa
    /// za svaku strategiju prođe kroz sve blokove sa fan-out-om i sastavi jedan ceo upit.
    ///
    /// Ako strategija ne može da se primeni baš na svaki takav blok, u ostalima se koristi prva druga koja
    /// može. Inače bi jedan nezgodan blok poništio popravku svih ostalih.
    /// </summary>
    public static class BlockRepair
    {
        public static (List<RewriteCandidate> Candidates, List<RewriteResult> NotApplicable) Propose(
            IReadOnlyList<AnalyzedBlock> blocks, IReadOnlyList<IRewriter> rewriters)
        {
            if (blocks.SelectMany(b => b.Verdicts).FirstOrDefault(v => v.RepeatedEarlier) is { } repeated)
            {
                // Popravili bismo jedan zbir, a drugi bi ostao uvećan. "Proveren" upit ne sme da bude takav.
                var reason = $"{SqlWriter.Aggregate(repeated.Aggregate)} sabira meru koja je ponovljena već u ranijem bloku";
                return ([], rewriters.Select(r => RewriteResult.NotApplicable(r.Name, reason)).ToList());
            }

            var broken = blocks.Where(b => b.HasFanOut).ToList();

            // Svaka strategija nad svakim blokom, jednom: attempts[blok][i] je ishod i-te strategije.
            var attempts = broken.ToDictionary(b => b.Name, b =>
            {
                var context = RewriteContext.Create(b.Plan, b.Catalog, b.Verdicts);
                return rewriters.Select(r => r.Rewrite(context)).ToList();
            });

            var candidates = new List<RewriteCandidate>();
            var notApplicable = new List<RewriteResult>();

            for (var i = 0; i < rewriters.Count; i++)
            {
                var name = rewriters[i].Name;
                if (attempts.Values.All(results => results[i].Candidate is null))
                {
                    var reasons = broken.Select(b => Prefix(blocks, b) + attempts[b.Name][i].NotApplicableReason);
                    notApplicable.Add(RewriteResult.NotApplicable(name, string.Join("; ", reasons)));
                    continue;
                }

                // Za svaki blok: ova strategija, a ako ne može, prva koja može.
                var chosen = broken.ToDictionary(b => b.Name,
                    b => attempts[b.Name][i].Candidate ?? attempts[b.Name].Select(r => r.Candidate).FirstOrDefault(c => c is not null));

                if (broken.FirstOrDefault(b => chosen[b.Name] is null) is { } hopeless)
                {
                    notApplicable.Add(RewriteResult.NotApplicable(name, $"{hopeless.Source.Label}: nijedna strategija nije primenljiva"));
                    continue;
                }

                string SqlOf(AnalyzedBlock b) => chosen.TryGetValue(b.Name, out var repaired) ? repaired!.Sql : SqlWriter.Query(b.Plan);
                var sql = QueryComposer.Compose(blocks, SqlOf, forCheck: false);
                if (candidates.Any(c => c.Sql == sql)) continue;   // ista kombinacija je već predložena

                var description = string.Join("; ", broken.Select(b =>
                {
                    var used = chosen[b.Name]!;
                    var strategy = used.Strategy == name ? "" : $"[{used.Strategy}] ";
                    return Prefix(blocks, b) + strategy + used.Description;
                }));
                candidates.Add(new RewriteCandidate(name, sql, description)
                {
                    CheckedSql = QueryComposer.Compose(blocks, SqlOf, forCheck: true)
                });
            }
            return (candidates, notApplicable);
        }

        private static string Prefix(IReadOnlyList<AnalyzedBlock> blocks, AnalyzedBlock block) =>
            blocks.Count == 1 ? "" : block.Source.Label + ": ";
    }
}

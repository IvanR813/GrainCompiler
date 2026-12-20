using GrainCompiler.Core.Ir;
using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    public enum HazardFindingKind
    {
        /// <summary>Mera se umnožava jednom ili više nezavisnih Many grana.</summary>
        FanOut,

        /// <summary>
        /// Ne možemo da odredimo mernu jedinicu (npr. kolona bez prefiksa, COUNT(*)).
        /// Nikad se ne tumači kao "bezbedno" (§4.2).
        /// </summary>
        Unknown
    }

    /// <param name="UnrelatedBranches">Jedinice grain-a koje umnožavaju red mere (prazno za Unknown).</param>
    public sealed record HazardFinding(
        AggregateExpr Aggregate,
        HazardFindingKind Kind,
        IReadOnlyList<GrainUnit> UnrelatedBranches,
        string Explanation);

    public sealed class HazardDetector
    {
        /// Svi nalazi za sve AggregateNode-ove u planu (prolazi kroz ceo plan).
        public IReadOnlyList<HazardFinding> Detect(RelNode plan, GrainAnalyzer analyzer)
        {
            var findings = new List<HazardFinding>();
            foreach (var agg in FindAggregates(plan))
                findings.AddRange(Check(agg, analyzer.Analyze(agg.Input), analyzer));
            return findings;
        }

        /// Nalazi za jedan AggregateNode. Vraća SAMO problematične agregate
        /// (FanOut ili Unknown); bezbedni i otporni se ne pojavljuju. Jedan nalaz po agregatu.
        public IReadOnlyList<HazardFinding> Check(AggregateNode agg, GrainDescriptor inputGrain, GrainAnalyzer analyzer)
        {
            var findings = new List<HazardFinding>();

            foreach (var aggregate in agg.Aggregates)
            {
                if (!AggregateSensitivity.IsDuplicationSensitive(aggregate.Kind, aggregate.Distinct)) continue;

                // Problem 5: nikad tiho "continue" — ne znamo = Unknown, ne "bezbedno".
                if (aggregate.Argument is not ColumnRef column)
                {
                    findings.Add(Unknown(aggregate,
                        "agregat nema prostu kolonu kao argument (npr. COUNT(*) ili izraz) — mera se ne može odrediti"));
                    continue;
                }

                if (column.Table is null)
                {
                    findings.Add(Unknown(aggregate,
                        $"kolona '{column.Column}' nema prefiks tabele — ne zna se kojoj tabeli pripada"));
                    continue;
                }

                if (!analyzer.TryGetUnit(column.Table, out var measureUnit))
                {
                    findings.Add(Unknown(aggregate,
                        $"alias '{column.Table}' nije poznat analyzer-u"));
                    continue;
                }

                var unrelated = inputGrain.UnrelatedTo(measureUnit).ToList();
                if (unrelated.Count > 0)
                {
                    var names = string.Join(", ", unrelated.Select(u => u.Alias ?? u.TableName));
                    findings.Add(new HazardFinding(
                        aggregate,
                        HazardFindingKind.FanOut,
                        unrelated,
                        $"{column.Table}.{column.Column} se umnožava jer grain sadrži i: {names}"));
                }
            }

            return findings;
        }

        private static HazardFinding Unknown(AggregateExpr aggregate, string reason) =>
            new(aggregate, HazardFindingKind.Unknown, [], reason);

        private static IEnumerable<AggregateNode> FindAggregates(RelNode node)
        {
            switch (node)
            {
                case AggregateNode agg:
                    foreach (var inner in FindAggregates(agg.Input)) yield return inner;
                    yield return agg;
                    break;
                case ProjectNode project:
                    foreach (var inner in FindAggregates(project.Input)) yield return inner;
                    break;
                case FilterNode filter:
                    foreach (var inner in FindAggregates(filter.Input)) yield return inner;
                    break;
                case JoinNode join:
                    foreach (var inner in FindAggregates(join.Left)) yield return inner;
                    foreach (var inner in FindAggregates(join.Right)) yield return inner;
                    break;
            }
        }
    }
}
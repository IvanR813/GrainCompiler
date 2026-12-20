using GrainCompiler.Core.Ir;
using System;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// Tabela iz §6: da li agregat menja vrednost kad se redovi njegove mere
    /// dupliraju (row-duplication hazard).
    ///
    /// SUM, COUNT(*), COUNT(expr), AVG        => osetljivi
    /// MIN, MAX                               => otporni (skup vrednosti se ne menja)
    /// COUNT(DISTINCT), AVG(DISTINCT), ili bilo
    /// koji agregat sa Distinct = true        => otporni na dupliranje redova
    ///
    /// NAPOMENA: "otporan" znači samo otporan na DUPLIRANJE REDOVA. Pitanje da li
    /// je DISTINCT ključ onaj koji korisnik misli (§6, "zavisi od identity") nije
    /// pokriveno ovde — to je Korak 13.
    /// </summary>
    public static class AggregateSensitivity
    {
        public static bool IsDuplicationSensitive(AggregateKind kind, bool distinct)
        {
            if (distinct) return false;

            return kind switch
            {
                AggregateKind.Sum => true,
                AggregateKind.CountStar => true,
                AggregateKind.CountExpr => true,
                AggregateKind.Avg => true,
                AggregateKind.Min => false,
                AggregateKind.Max => false,
                AggregateKind.CountDistinct => false,
                AggregateKind.AvgDistinct => false,
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
            };
        }
    }
}
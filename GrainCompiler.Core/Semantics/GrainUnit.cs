using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// Jedna tabela/alias u JOIN stablu upita.
    ///
    /// VAŽNO — značenje ParentUnit: to je jedinica na koju je ova tabela
    /// "zakačena" u REDOSLEDU SPAJANJA (postojeća jedinica iz ON uslova), a NE
    /// nužno roditelj u smislu FK-a. U "FROM orders JOIN customer" je customer
    /// zakačen na orders, iako je u bazi customer roditelj. Zato se smer
    /// kardinalnosti čuva eksplicitno, za OBA smera ove ivice:
    ///   FromParent = ParentUnit -> ova jedinica
    ///   ToParent   = ova jedinica -> ParentUnit
    /// Oba su null samo za koren (prva FROM tabela).
    /// </summary>
    public sealed class GrainUnit
    {
        public required string TableName { get; init; }
        public string? Alias { get; init; }
        public GrainUnit? ParentUnit { get; init; }

        public CardinalityFact? FromParent { get; init; }
        public CardinalityFact? ToParent { get; init; }

        public IEnumerable<GrainUnit> Ancestors()
        {
            var current = ParentUnit;
            while (current is not null)
            {
                yield return current;
                current = current.ParentUnit;
            }
        }

        /// <summary>
        /// Da li red ove jedinice jednoznačno određuje (najviše jedan) red
        /// jedinice <paramref name="target"/> u rezultatu spajanja?
        ///
        /// Put od ove jedinice do target-a ide kroz JOIN stablo: najpre "nagore"
        /// do zajedničkog pretka, pa "nadole". Svaki korak mora biti One/Opt;
        /// jedan Many korak znači da se red ove jedinice umnožava.
        /// </summary>
        public bool Determines(GrainUnit target)
        {
            if (ReferenceEquals(this, target)) return true;

            var myChain = ChainToRoot(this);
            var targetChain = ChainToRoot(target);

            // zajednički predak = prvi element mog lanca koji je i u lancu target-a
            GrainUnit? common = myChain.FirstOrDefault(u => targetChain.Any(t => ReferenceEquals(t, u)));
            if (common is null)
                throw new InvalidOperationException(
                    $"Jedinice '{TableName}' i '{target.TableName}' nisu u istom JOIN stablu.");

            // nagore: this -> ... -> common
            foreach (var unit in myChain.TakeWhile(u => !ReferenceEquals(u, common)))
            {
                if (unit.ToParent is null || unit.ToParent.Kind == CardinalityKind.Many)
                    return false;
            }

            // nadole: common -> ... -> target
            foreach (var unit in targetChain.TakeWhile(u => !ReferenceEquals(u, common)))
            {
                if (unit.FromParent is null || unit.FromParent.Kind == CardinalityKind.Many)
                    return false;
            }

            return true;
        }

        private static List<GrainUnit> ChainToRoot(GrainUnit unit)
        {
            var chain = new List<GrainUnit> { unit };
            chain.AddRange(unit.Ancestors());
            return chain;
        }
    }
}
using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// Poreklo jednog cardinality zaključka (§4.2): odakle dokaz dolazi i na
    /// kom nivou važi. Namerno odvojeno od EvidenceLevel — dva zaključka mogu
    /// imati isti EvidenceLevel, a različit Provenance, i ta razlika se ne sme
    /// izgubiti (npr. "Enforced preko FK-a" i "Enforced preko UNIQUE-a" nisu
    /// isti dokaz, iako su oba Enforced).
    /// </summary>
    /// <param name="Source">Npr. "FK constraint", "UNIQUE constraint", "query predicate".</param>
    /// <param name="Scope">
    /// "schema" za zaključke izvedene direktno iz šeme (Korak 4);
    /// "query-local" za query-local refinement (Korak 7, §8.2) — refinement
    /// rezultat NE nasleđuje schema-level Provenance/EvidenceLevel, nosi svoj.
    /// </param>
    public sealed record Provenance(string Source, string Scope)
    {
        public static Provenance SchemaForeignKey { get; } = new("FK constraint", "schema");
        public static Provenance SchemaUnique { get; } = new("UNIQUE constraint", "schema");
    }
}

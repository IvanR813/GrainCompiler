using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// Koliko jak je dokaz iza jednog cardinality/grain zaključka (§4.2).
    ///
    /// VAŽNO (iz specifikacije): ovo NIJE totalno uređena skala poverenja.
    /// Dva CardinalityFact objekta sa različitim EvidenceLevel vrednostima se
    /// ne smeju automatski porediti kao "jači"/"slabiji" bez pogleda na
    /// Provenance (izvor + scope) — ovaj enum je gruba orijentacija, ne
    /// jedinstvena metrika. Slab dokaz nikad ne sme proizvesti jači claim
    /// (§4.2) — kad cardinality ne može da se dokaže, ishod je Unknown ili
    /// Conflict, nikad optimistična pretpostavka.
    /// </summary>
    public enum EvidenceLevel
    { 
        /// <summary>Garantovano aktivnim DB constraint-om (npr. FK sa PRAGMA foreign_keys stvarno uključenim).</summary>
        Enforced,
        /// <summary>Metapodatak postoji (npr. FK je deklarisan u šemi), ali enforcement nije potvrđen.</summary>
        Declared,
        /// <summary>Potvrđeno nad konkretnim podacima (data profiling). Nije uvedeno pre stretch faze (Korak 16+).</summary>
        Observed,
        /// <summary>Zaključeno statičkom analizom (npr. query-local refinement, Korak 7).</summary>
        Inferred,
        /// <summary>Nema dovoljno dokaza da se izvede bilo kakav cardinality zaključak.</summary>
        Unknown,
        /// <summary>Dokazi se sukobljavaju (npr. šema tvrdi uniqueness, profiling nalazi suprotno).</summary>
        Conflict
    }
}

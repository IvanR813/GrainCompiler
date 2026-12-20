using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// Jedan cardinality zaključak sa punim evidence modelom (§4.2): ne samo
    /// One/Opt/Many (CardinalityKind), nego i koliko jak je dokaz i odakle
    /// dolazi.
    ///
    /// NAPOMENA O IMENOVANJU: ilustrativni skelet u tehničkoj specifikaciji
    /// (sekcija 5) imenuje prvi parametar "Value" ("CardinalityFact(Cardinality
    /// Value, ...)"). Ovde se zove "Kind" da bi odgovaralo imenu enuma koji već
    /// postoji u tvom kodu (CardinalityKind, iz GrainAnalyzer/GrainDescriptor)
    /// — funkcionalno identično, samo dosledno tvom postojećem imenovanju.
    /// </summary>
    public sealed record CardinalityFact(CardinalityKind Kind, EvidenceLevel Evidence, Provenance Provenance);
}

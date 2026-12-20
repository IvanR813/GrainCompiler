using GrainCompiler.Core.Catalog;
using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// Iz koje tačke jedne FK relacije gledamo cardinality (§4.1). Jedna FK
    /// relacija uvek nosi DVA odvojena zaključka — jedan po smeru — zato ovaj
    /// enum postoji kao eksplicitan treći parametar umesto da se pravi
    /// nagađanje na osnovu redosleda argumenata.
    /// </summary>
    public enum ForeignKeyDirection
    {
        /// <summary>Od deteta (tabela koja fizički nosi FK kolonu, npr. orders) ka roditelju (npr. customer).</summary>
        ChildToParent,

        /// <summary>Od roditelja (npr. customer) ka detetu (npr. orders).</summary>
        ParentToChild
    }

    /// <summary>
    /// Izvodi schema-level cardinality — BEZ ikakvog query-specific konteksta —
    /// iz jedne FK relacije, po minimalnim pravilima iz §4.1.
    ///
    /// Sada je public (bio internal): GrainAnalyzer ga prima kroz javni
    /// konstruktor, pa bi internal tip izazvao grešku o nedoslednoj vidljivosti
    /// (problem 20 je time rešen unapred).
    /// </summary>
    public interface ISchemaCardinalityInferer
    {
        CardinalityFact InferFromForeignKey(ForeignKeyInfo fk, SchemaCatalog catalog, ForeignKeyDirection direction);
    }
}
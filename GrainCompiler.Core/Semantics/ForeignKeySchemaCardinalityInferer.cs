using GrainCompiler.Core.Catalog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// V1 implementacija ISchemaCardinalityInferer po minimalnim pravilima §4.1:
    ///
    ///   FK child -> parent           => One (sve FK kolone NOT NULL) / Opt (bar jedna nullable)
    ///   parent -> child (FK kolone NISU pokrivene ključem deteta) => Many
    ///   parent -> child (FK kolone SADRŽE ceo ključ deteta: PK ili UNIQUE) => 1:1, pa One/Opt kao gore
    ///
    /// Runda 4: "FK kolone su unique" se sad pita preko TableInfo.IsUniqueOn (skup kolona sadrži ceo
    /// ključ), a ne "svaka kolona pojedinačno IsUnique". Zato PK/UNIQUE koji je ujedno FK (1:1
    /// ekstenzija) radi, a FK na jednu kolonu složenog ključa ostaje Many.
    ///
    /// NE POKRIVA (van V1 obima §4.1): profiling-based OBSERVED nivo, CONFLICT detekciju, ni kolacije
    /// (UNIQUE sa drugom kolacijom od kolone).
    /// </summary>
    public sealed class ForeignKeySchemaCardinalityInferer : ISchemaCardinalityInferer
    {
        public CardinalityFact InferFromForeignKey(ForeignKeyInfo fk, SchemaCatalog catalog, ForeignKeyDirection direction)
        {
            var evidence = catalog.ForeignKeysEnforced ? EvidenceLevel.Enforced : EvidenceLevel.Declared;
            var provenance = Provenance.SchemaForeignKey;
            var childTable = catalog.Tables[fk.FromTable];

            var fkColumnsNotNull = AreAllNotNull(childTable, fk.FromColumns);
            var fkColumnsUnique = childTable.IsUniqueOn(fk.FromColumns);

            var kind = direction switch
            {
                ForeignKeyDirection.ChildToParent => fkColumnsNotNull ? CardinalityKind.One : CardinalityKind.Opt,
                // §4.1: FK + UNIQUE (na FK kolonama u detetu) => u suštini 1:1 odnos,
                // pa parent -> child prestaje da bude Many.
                ForeignKeyDirection.ParentToChild => fkColumnsUnique
                    ? (fkColumnsNotNull ? CardinalityKind.One : CardinalityKind.Opt)
                    : CardinalityKind.Many,
                _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, null)
            };
            return new CardinalityFact(kind, evidence, provenance);
        }

        private static bool AreAllNotNull(TableInfo table, IReadOnlyList<string> columnNames) =>
            columnNames.All(name =>
            {
                var column = table.FindColumn(name)
                    ?? throw new InvalidOperationException($"Kolona '{name}' ne postoji u tabeli '{table.Name}'.");
                return !column.IsNullable;
            });
    }
}
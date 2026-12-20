using System;
using System.Collections.Generic;
using System.Linq;

namespace GrainCompiler.Core.Catalog
{
    /// <summary>
    /// Namerno BEZ IsPrimaryKey / IsUnique (problemi 16-18): ta dva flaga po koloni ne mogu da
    /// iskažu složeni ključ — za PRIMARY KEY (a, b) bi obe kolone ispale "unique" same za sebe, što je
    /// opasan smer greške. Jedinstvenost se sad pita preko TableInfo.IsUniqueOn(skup kolona).
    /// </summary>
    public sealed record ColumnInfo(string Name, string SqlType, bool IsNullable);

    public enum KeyKind { PrimaryKey, Unique }

    /// <summary>Jedan ključ tabele = SKUP kolona koji zajedno jednoznačno određuje red.</summary>
    public sealed record KeyInfo(KeyKind Kind, IReadOnlyList<string> Columns);

    /// <param name="ToColumns">
    /// Ciljne kolone FK-a. Za "REFERENCES t" bez liste kolona (problem 19) to su PK kolone ciljne tabele;
    /// prazno samo ako se ciljna tabela ne može razrešiti (tada ga analyzer glasno ne prepoznaje kao FK).
    /// </param>
    public sealed record ForeignKeyInfo(string FromTable, IReadOnlyList<string> FromColumns,
                                         string ToTable, IReadOnlyList<string> ToColumns);

    public sealed record TableInfo(string Name, IReadOnlyList<ColumnInfo> Columns,
                                    IReadOnlyList<ForeignKeyInfo> ForeignKeys,
                                    IReadOnlyList<KeyInfo> Keys)
    {
        public IReadOnlyList<string> PrimaryKey =>
            Keys.FirstOrDefault(k => k.Kind == KeyKind.PrimaryKey)?.Columns ?? Array.Empty<string>();

        public ColumnInfo? FindColumn(string name) =>
            Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Da li vrednosti ovih kolona jednoznačno određuju red (najviše jedan red po kombinaciji)?
        /// Tačno kad skup SADRŽI ceo neki ključ — jedna kolona iz složenog ključa NIJE dovoljna.
        /// Za Korak 7: "equality nad PK/UNIQUE" znači baš ovo, nad SVIM kolonama ključa.
        /// </summary>
        public bool IsUniqueOn(IEnumerable<string> columns)
        {
            var given = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
            return Keys.Any(k => k.Columns.Count > 0 && k.Columns.All(given.Contains));
        }
    }
}
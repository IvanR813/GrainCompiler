using System;
using System.Collections.Generic;
using System.Linq;

namespace GrainCompiler.Core.Catalog
{
    /// <summary>
    /// Namerno BEZ IsPrimaryKey / IsUnique (problemi 16-18): ta dva flaga po koloni ne mogu da
    /// iskažu složeni ključ - za PRIMARY KEY (a, b) bi obe kolone ispale "unique" same za sebe, što je
    /// opasan smer greške. Jedinstvenost se sad pita preko TableInfo.IsUniqueOn(skup kolona).
    /// </summary>
    /// <param name="HasBinaryCollation">
    /// false za npr. COLLATE NOCASE: tada 'x' = 'X', pa jednakost ne određuje tačno jednu vrednost.
    /// </param>
    public sealed record ColumnInfo(string Name, string SqlType, bool IsNullable, bool HasBinaryCollation = true)
    {
        /// Samo za kolone rezultata bloka: zašto se ista vrednost već ponavlja unutar bloka (null = ne ponavlja se).
        /// Npr. "WITH j AS (SELECT o.amount FROM orders o JOIN payments p ...)": svaki iznos je u j onoliko
        /// puta koliko porudžbina ima uplata, pa je SUM(j.amount) sumnjiv iako se spoljni upit ne spaja ni sa čim.
        public string? RepeatedBy { get; init; }

        /// Kako SQLite poredi kolonu. Kad se grupe razlikuju (npr. INTEGER = TEXT), SQLite pretvara
        /// vrednosti, pa broj 1 odgovara i tekstu '1' i tekstu '01'.
        public ComparisonGroup ComparisonGroup
        {
            get
            {
                var type = SqlType.ToUpperInvariant();   // redosled pravila je iz SQLite dokumentacije
                if (type == "ANY") return ComparisonGroup.Unknown;   // u STRICT tabeli ANY čuva i 1 i '1'
                if (type.Contains("INT")) return ComparisonGroup.Number;
                if (type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT")) return ComparisonGroup.Text;
                if (type.Contains("BLOB") || type.Length == 0) return ComparisonGroup.Raw;
                return ComparisonGroup.Number;
            }
        }
    }

    public enum ComparisonGroup { Number, Text, Raw, Unknown }

    /// Derived = ključ rezultata WITH dela ili podupita, izveden iz njegovog GROUP BY i spojeva.
    public enum KeyKind { PrimaryKey, Unique, Derived }

    /// <summary>Jedan ključ tabele = SKUP kolona koji zajedno jednoznačno određuje red.</summary>
    public sealed record KeyInfo(KeyKind Kind, IReadOnlyList<string> Columns)
    {
        /// Odakle znamo da je ovo ključ. Iz šeme (PK/UNIQUE) uvek Enforced: SQLite ih uvek sprovodi.
        /// Observed = jedinstveno u podacima; Declared = korisnik je rekao; Conflict = rekao je, a podaci kažu suprotno.
        public EvidenceLevel Evidence { get; init; } = EvidenceLevel.Enforced;

        /// Ključ koji sme da se koristi u dokazu. Conflict ne sme.
        public bool Usable => Evidence != EvidenceLevel.Conflict;

        /// Ključ koji garantuje sama baza, ili je izveden samo iz takvih ključeva (Inferred).
        /// Popravke smeju da koriste SAMO ovakve ključeve.
        public bool Proven => Evidence is EvidenceLevel.Enforced or EvidenceLevel.Inferred;

        /// NULL se u ovom ključu ponaša kao obična vrednost: red sa NULL postoji najviše jednom. Važi za
        /// GROUP BY (sve NULL vrednosti su jedna grupa), a ne važi za UNIQUE u SQLite-u.
        public bool NullSafe { get; init; }
    }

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
        /// Rezultat bloka (WITH dela ili podupita), a ne prava tabela. Takva tabela nema rowid.
        public bool IsDerived { get; init; }

        public IReadOnlyList<string> PrimaryKey =>
            Keys.FirstOrDefault(k => k.Kind == KeyKind.PrimaryKey)?.Columns ?? Array.Empty<string>();

        public ColumnInfo? FindColumn(string name) =>
            Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Da li vrednosti ovih kolona jednoznačno određuju red (najviše jedan red po kombinaciji)?
        /// Tačno kad skup SADRŽI ceo neki ključ - jedna kolona iz složenog ključa NIJE dovoljna.
        /// Za Korak 7: "equality nad PK/UNIQUE" znači baš ovo, nad SVIM kolonama ključa.
        /// </summary>
        public bool IsUniqueOn(IEnumerable<string> columns)
        {
            var given = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
            return Keys.Any(k => k.Usable && k.Columns.All(given.Contains));
        }

        /// Isto pitanje, ali se računaju samo ključevi koje baza garantuje.
        public bool IsProvenUniqueOn(IEnumerable<string> columns)
        {
            var given = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
            return Keys.Any(k => k.Proven && k.Columns.All(given.Contains));
        }
    }
}
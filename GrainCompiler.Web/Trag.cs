using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Rewrite;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Web;

/// <param name="Opis">Red druge tabele uz koji se red mere pojavio, npr. "12 · sveska".</param>
/// <param name="Ponovljeno">Isti red mere je u istoj grupi već jednom uračunat.</param>
public sealed record Pojava(string Opis, string Grupa, bool Ponovljeno);

/// Jedan red mere i sva mesta na kojima se pojavio posle spoja.
public sealed record TragReda(string Opis, object? Vrednost, IReadOnlyList<Pojava> Pojave, int JosPojava);

/// <param name="Upit">Šta vraća upit onako kako je napisan.</param>
/// <param name="Tacno">Isti agregat kad se svaki red mere u grupi uračuna jednom.</param>
public sealed record GrupaTraga(string Naziv, object? Upit, object? Tacno, bool Razlika);

/// <param name="Izvor">Tabela mere, npr. "orders".</param>
/// <param name="Spojeno">Tabele čiji se redovi prikazuju posle spoja, npr. "order_items".</param>
/// <param name="PreKraja">Upit posle ovoga ima još korak (HAVING, LIMIT ili spoljni blok), pa grupe nisu konačan rezultat.</param>
public sealed record Trag(string Izvor, string Spojeno, IReadOnlyList<TragReda> Redovi, int JosRedova,
                          int NajvisePuta, IReadOnlyList<GrupaTraga> Grupe, int JosGrupa, bool PreKraja);

/// <summary>
/// Za jedan agregat prati redove mere kroz spoj, nad podacima iz demo baze. Presudu ne donosi: ona dolazi iz
/// HazardDetector-a. Ovde se samo pokazuje šta ta presuda znači na konkretnim redovima.
///
///   SELECT grupa, id mere, vrednost, opis ostalih tabela FROM isti spoj WHERE isti uslov
///
/// Isti "id mere" u istoj grupi drugi put znači da se ta vrednost ponovo sabira.
/// </summary>
public static class PratilacRedova
{
    private const int NajviseRedova = 8;
    private const int NajvisePojava = 6;
    private const int NajviseGrupa = 8;
    private const int NajviseIzBaze = 2000;

    /// Vraća trag, ili razlog zbog kog redovi ne mogu da se prikažu.
    public static (Trag? Trag, string? Razlog) Prati(SqliteConnection veza, IReadOnlyList<AnalyzedBlock> blokovi, AggregateVerdict presuda)
    {
        if (presuda.MeasureTables is not { Count: > 0 } mere)
            return (null, "Ne zna se koji red se meri, pa nema šta da se prati.");
        if (presuda.Kind == VerdictKind.Unknown)
            return (null, "Mera nije vezana za redove jedne tabele, pa ponavljanje ne može pouzdano da se prikaže.");
        if (!AggregateSensitivity.IsDuplicationSensitive(presuda.Aggregate.Kind, presuda.Aggregate.Distinct))
            return (null, "Redovi mogu da se ponove, ali ovom agregatu to ne menja rezultat.");
        // CASE i COALESCE mogu da daju vrednost i kad je red LEFT JOIN-a prazan, a tada nema reda koji se prati.
        if (presuda.MeasureExpr is not (ColumnRef or Arithmetic))
            return (null, "Prikaz redova postoji samo kad se sabira kolona ili račun sa kolonama.");

        var indeks = blokovi.ToList().FindIndex(b => b.Verdicts.Any(v => ReferenceEquals(v.Aggregate, presuda.Aggregate)));
        if (indeks < 0) return (null, "Prikaz redova nije dostupan za ovaj deo upita.");
        var blok = blokovi[indeks];
        var delovi = PlanParts.Of(blok.Plan);
        var cinjenice = QueryFacts.From(delovi.Input, blok.Catalog);
        if (cinjenice.Tables.Count == 1)
            return (null, "Upit čita samo jednu tabelu, pa nema spoja koji bi umnožio redove.");

        var identitet = new List<string>();
        foreach (var alias in mere)
        {
            if (Identitet(alias, cinjenice.Tables[alias]) is not { } kolone)
                return (null, $"Rezultat '{alias}' nema ključ po kom bi se njegovi redovi razlikovali.");
            identitet.AddRange(kolone);
        }

        var grupa = (delovi.Aggregate?.GroupKeys ?? []).Select(SqlWriter.Expr).ToList();
        // Za naziv grupe uzimaju se kolone koje se vide u SELECT listi (ime kupca), a ne nužno sam ključ grupe.
        var nazivi = delovi.Project.Items.OfType<ExprOutput>().Where(i => i.Expr is ColumnRef).Select(i => SqlWriter.Expr(i.Expr)).ToList();
        if (nazivi.Count == 0) nazivi = grupa;

        var ostale = (presuda.MultipliedBy.Count > 0 ? presuda.MultipliedBy : cinjenice.JoinOrder)
            .Where(a => !mere.Contains(a, StringComparer.OrdinalIgnoreCase)).Take(3).ToList();
        var opisMere = mere.SelectMany(a => Opis(a, cinjenice.Tables[a])).ToList();
        var opisOstalih = ostale.SelectMany(a => Opis(a, cinjenice.Tables[a])).ToList();
        string Naziv(string alias) => cinjenice.Tables[alias].IsDerived ? alias : cinjenice.Tables[alias].Name;

        // Kad je tabela više, uz svaki deo opisa stoji i njeno ime: "customer 1 · Ana, orders 2".
        string OpisReda(object?[] vrednosti, IReadOnlyList<string> tabele)
        {
            var delici = new List<string>();
            var od = 0;
            foreach (var alias in tabele)
            {
                var broj = Opis(alias, cinjenice.Tables[alias]).Count();
                delici.Add((tabele.Count > 1 ? Naziv(alias) + " " : "") + Tekst(vrednosti[od..(od + broj)]));
                od += broj;
            }
            return string.Join(", ", delici);
        }
        var mera = SqlWriter.Expr(presuda.MeasureExpr);

        string Kolone(string prefiks, IEnumerable<string> izrazi) => string.Concat(izrazi.Select((x, i) => $", {x} AS {prefiks}{i}"));
        var izvor = "FROM " + SqlWriter.From(delovi.Joins) + (delovi.Filter is null ? "" : "\nWHERE " + SqlWriter.Expr(delovi.Filter.Predicate));
        var ranije = blokovi.Take(indeks).ToList();
        ResultSet Pokreni(string sql) => ResultSet.Run(veza, QueryComposer.With(ranije, b => SqlWriter.Query(b.Plan), sql));

        try
        {
            var redovi = Pokreni($"SELECT * FROM (SELECT {mera} AS mera{Kolone("g", grupa)}{Kolone("n", nazivi)}{Kolone("d", identitet)}" +
                                 $"{Kolone("m", opisMere)}{Kolone("o", opisOstalih)} {izvor}) WHERE d0 IS NOT NULL ORDER BY d0 LIMIT {NajviseIzBaze}").Rows;

            int posleGrupe = 1 + grupa.Count, posleNaziva = posleGrupe + nazivi.Count, posleId = posleNaziva + identitet.Count,
                posleMere = posleId + opisMere.Count;
            var vidjeno = new HashSet<string>();
            var praceni = redovi
                .GroupBy(r => Kljuc(r[posleNaziva..posleId]))
                .Select(g => (Prvi: g.First(), Pojave: g.Select(r => new Pojava(
                    OpisReda(r[posleMere..], ostale), Tekst(r[posleGrupe..posleNaziva]),
                    !vidjeno.Add(g.Key + "\u0002" + Kljuc(r[1..posleGrupe])))).ToList()))
                .ToList();
            if (praceni.Count > NajviseRedova)   // kad ne staju svi, važniji su oni koji se ponavljaju
                praceni = praceni.OrderByDescending(p => p.Pojave.Count(x => x.Ponovljeno)).ToList();

            var imena = string.Concat(nazivi.Select((_, i) => $"n{i}, "));
            var grupisi = grupa.Count == 0 ? "" : " GROUP BY " + string.Join(", ", grupa.Select((_, i) => $"g{i}"));
            var poredak = grupa.Count == 0 ? "" : " ORDER BY " + string.Join(", ", grupa.Select((_, i) => $"g{i}"));
            var agregat = SqlWriter.AggregateOver(presuda.Aggregate, "mera");
            var ulaz = $"{mera} AS mera{Kolone("g", grupa)}{Kolone("n", nazivi)}{Kolone("d", identitet)} {izvor}";
            var upit = Pokreni($"SELECT {imena}{agregat} FROM (SELECT {ulaz}){grupisi}{poredak}").Rows;
            var tacno = Pokreni($"SELECT {imena}{agregat} FROM (SELECT DISTINCT {ulaz}){grupisi}{poredak}").Rows;
            var grupe = upit.Zip(tacno, (a, b) => new GrupaTraga(grupa.Count == 0 ? "ukupno" : Tekst(a[..^1]), a[^1], b[^1],
                                                                ResultSet.Canon(a[^1]) != ResultSet.Canon(b[^1]))).ToList();

            return (new Trag(
                string.Join(" × ", mere.Select(Naziv)),
                string.Join(" × ", ostale.Select(Naziv)),
                praceni.Take(NajviseRedova).Select(p => new TragReda(OpisReda(p.Prvi[posleId..posleMere], mere), p.Prvi[0],
                    p.Pojave.Take(NajvisePojava).ToList(), Math.Max(0, p.Pojave.Count - NajvisePojava))).ToList(),
                Math.Max(0, praceni.Count - NajviseRedova),
                praceni.Count == 0 ? 0 : praceni.Max(p => p.Pojave.GroupBy(x => x.Grupa).Max(g => g.Count())),
                grupe.Take(NajviseGrupa).ToList(),
                Math.Max(0, grupe.Count - NajviseGrupa),
                PreKraja: indeks < blokovi.Count - 1 || blok.Source.Presentation is { CutsRows: true }), null);
        }
        catch (SqliteException e) when (e.SqliteErrorCode != SQLitePCL.raw.SQLITE_INTERRUPT)
        {
            return (null, "Redovi ne mogu da se prikažu za ovaj upit. Presuda i dalje važi.");
        }
    }

    /// Kolone koje razlikuju redove tabele: ključ bez NULL vrednosti, ili rowid ako je tabela prava.
    private static IReadOnlyList<string>? Identitet(string alias, TableInfo tabela)
    {
        var kljuc = tabela.Keys.FirstOrDefault(k => k.Proven && k.Columns.Count > 0 && k.Columns.All(c => !tabela.FindColumn(c)!.IsNullable));
        if (kljuc is not null) return kljuc.Columns.Select(c => Kolona(alias, c)).ToList();
        return tabela.IsDerived ? null : [Kolona(alias, "rowid")];
    }

    /// Ključ i prva tekstualna kolona: dovoljno da čovek prepozna red ("11 · knjiga").
    private static IEnumerable<string> Opis(string alias, TableInfo tabela)
    {
        var kljuc = tabela.PrimaryKey.Count > 0 ? tabela.PrimaryKey
            : tabela.Keys.FirstOrDefault(k => k.Proven && k.Columns.Count > 0)?.Columns ?? tabela.Columns.Take(1).Select(c => c.Name).ToList();
        var tekst = tabela.Columns.FirstOrDefault(c => c.ComparisonGroup == ComparisonGroup.Text && !kljuc.Contains(c.Name))?.Name;
        return kljuc.Take(2).Concat(tekst is null ? [] : new[] { tekst }).Select(c => Kolona(alias, c));
    }

    private static string Kolona(string alias, string kolona) => SqlWriter.Column(new ColumnRef { Table = alias, Column = kolona });
    private static string Tekst(IEnumerable<object?> vrednosti) => string.Join(" · ", vrednosti.Select(v => v ?? "NULL"));
    private static string Kljuc(IEnumerable<object?> vrednosti) => string.Join("\u0001", vrednosti.Select(ResultSet.Canon));
}

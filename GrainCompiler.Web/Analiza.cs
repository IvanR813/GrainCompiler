using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using static SQLitePCL.raw;

namespace GrainCompiler.Web;

public sealed record Cvor(string Vrsta, string Opis, IReadOnlyList<Cvor> Deca);
public sealed record Tabela(IReadOnlyList<string> Kolone, IReadOnlyList<IReadOnlyList<object?>> Redovi);
public sealed record Blok(string Naziv, string? Kljuc, Cvor Plan);
public sealed record Presuda(string Agregat, string Blok, string Vrsta, string Objasnjenje,
                             IReadOnlyList<string> Koraci, IReadOnlyList<string> Pretpostavke,
                             string Funkcija, Trag? Trag, string? BezTraga, IReadOnlyList<Raspon> Oznake);
public sealed record Popravka(string Strategija, string Opis, string Ishod, bool Prosla, string Sql);
public sealed record Kontraprimer(string Podaci, string Tacno, string Upit);
/// <param name="Vrsta">Po njoj stranica bira prikaz: "baza", "neispravno", "nepodrzano" ili "prekinuto".</param>
public sealed record Greska(string Vrsta, string Faza, string Poruka)
{
    /// Za greške u bazi: polje ("sema" ili "podaci") i deo teksta koji nije prošao.
    public string? Gde { get; init; }
    public Raspon? Mesto { get; init; }
    public string? Savet { get; init; }
}
public sealed record Odgovor(
    Greska? Greska,
    IReadOnlyList<Presuda>? Presude = null,
    IReadOnlyList<Blok>? Blokovi = null,
    Tabela? Rezultat = null,
    Popravka? Izabrana = null,
    Tabela? IspravljenRezultat = null,
    IReadOnlyList<Popravka>? Popravke = null,
    Kontraprimer? Kontraprimer = null,
    IReadOnlyList<string>? Kljucevi = null,
    IReadOnlyList<string>? Napomene = null,
    IReadOnlyList<OpisTabele>? Tabele = null);

/// Tanak sloj oko GrainCompilerPipeline-a: napravi bazu od korisnikove šeme, pozove Compile i rezultat
/// prepiše u oblik koji app.js ume da nacrta. Ovde nema nikakvog zaključivanja.
public static class Analiza
{
    private const int NajviseRedova = 100;

    public static Odgovor Pokreni(string tabele, string podaci, string sql, bool traziKljuceve)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return new Odgovor(new Greska("neispravno", "Upit je prazan", "Upiši SELECT upit ili izaberi primer."));

        using var veza = Baza.Otvori();
        if (Baza.Popuni(veza, tabele, podaci) is { } greska) return new Odgovor(greska);
        try
        {
            var opis = Baza.Opisi(veza);
            return Analiziraj(veza, sql, traziKljuceve) with { Tabele = opis };
        }
        catch (SqliteException e) when (e.SqliteErrorCode == SQLITE_INTERRUPT)
        {
            return new Odgovor(Baza.Prekinuto());
        }
    }

    private static Odgovor Analiziraj(SqliteConnection veza, string sql, bool traziKljuceve)
    {
        var pipeline = new GrainCompilerPipeline(new PipelineOptions { DiscoverKeys = traziKljuceve });
        var rezultat = pipeline.Compile(veza, sql);

        if (rezultat.Error is not null)
        {
            return new Odgovor(rezultat.Status == CompileStatus.Unsupported
                ? new Greska("nepodrzano", "Ovaj upit još nije podržan", rezultat.Error)
                : new Greska("neispravno", "Upit nije ispravan", rezultat.Error));
        }

        var izabrana = rezultat.Chosen;
        return new Odgovor(
            Greska: null,
            Presude: rezultat.Verdicts.Select(p => Prikazi(p, veza, rezultat.Blocks, sql)).ToList(),
            Blokovi: rezultat.Blocks.Select(Prikazi).ToList(),
            Rezultat: Procitaj(veza, sql),
            Izabrana: izabrana is null ? null : Prikazi(izabrana),
            IspravljenRezultat: izabrana is null ? null : Procitaj(veza, izabrana.Candidate.Sql),
            Popravke: rezultat.Candidates.Select(Prikazi).ToList(),
            Kontraprimer: rezultat.OriginalCheck?.Counterexample is { } k
                ? new Kontraprimer(k.Data, k.Expected.ToString(), k.Actual.ToString())
                : null,
            Kljucevi: rezultat.KeySuggestions.Select(Prikazi).ToList(),
            Napomene: rezultat.LossNotes.Select(Prikazi).ToList());
    }

    private static Blok Prikazi(AnalyzedBlock b) => new(
        b.Source.Label,
        b.Output is null ? null
            : b.Output.Keys.Count == 0 ? "bez ključa"
            : b.Output.Keys.Any(k => k.Columns.Count == 0) ? "najviše jedan red"
            : "ključ: " + string.Join(" ili ", b.Output.Keys.Select(k => string.Join(", ", k.Columns))),
        PlanUStablo(b.Plan));

    private static Presuda Prikazi(AggregateVerdict p, SqliteConnection veza, IReadOnlyList<AnalyzedBlock> blokovi, string sql)
    {
        var (trag, razlog) = PratilacRedova.Prati(veza, blokovi, p);
        return new Presuda(
            // SqlWriter račun uvek stavlja u zagrade, a ovde već stoji unutar zagrada funkcije: SUM((a * b)) → SUM(a * b).
            p.Aggregate.Argument is Arithmetic racun ? SqlWriter.AggregateOver(p.Aggregate, SqlWriter.Expr(racun)[1..^1]) : SqlWriter.Aggregate(p.Aggregate),
            p.Block,
            p.Kind.ToString(),
            p.Explanation,
            p.Steps.Select(s => $"{s.Alias} je određena ključem ({string.Join(", ", s.Key.Columns)}). {string.Join("; ", s.Because)}").ToList(),
            p.Assumptions.Select(s => $"({string.Join(", ", s.Key.Columns)}) je jedinstveno u {s.Alias} " +
                                      (s.Key.Evidence == EvidenceLevel.Observed ? "[viđeno u podacima]" : "[tvrdi korisnik]")).ToList(),
            p.Aggregate.Kind switch
            {
                AggregateKind.CountStar or AggregateKind.CountExpr or AggregateKind.CountDistinct => "COUNT",
                AggregateKind.Avg or AggregateKind.AvgDistinct => "AVG",
                _ => p.Aggregate.Kind.ToString().ToUpperInvariant()
            },
            trag,
            razlog,
            p.MultipliedBy.Select(alias => OznakaUSqlu.Spoj(sql, alias)).OfType<Raspon>().ToList());
    }

    private static string Prikazi(KeySuggestion s)
    {
        var kljuc = $"{s.Table} ({string.Join(", ", s.Columns)})";
        return s.Support switch
        {
            KeySupport.Holds => $"{kljuc}: verovatno je ključ koji nije zapisan, {s.Evidence}. {s.CreateIndexSql}",
            KeySupport.Contradicted => $"{kljuc}: nije ključ, {s.Evidence}. Umnožavanje je stvarno.",
            KeySupport.TooFewRows => $"{kljuc}: iz podataka se ne može reći da li je ključ, {s.Evidence}.",
            _ => s.Evidence + "."
        };
    }

    private static string Prikazi(LossNote n) => n.Lost > 0
        ? $"{n.Lost} od {n.Total} redova tabele {n.Table} nije u rezultatu, jer nema para u: {string.Join(", ", n.Because)} (npr. {n.Example})."
        : $"{n.Table}: za sada nijedan red ne nestaje, ali ništa ne garantuje par u: {string.Join(", ", n.Because)}.";

    private static Popravka Prikazi(CandidateCheck k) => new(
        k.Candidate.Strategy,
        k.Candidate.Description,
        k.Outcome.Status == VerificationStatus.Pass ? $"provereno na {k.Outcome.DatabasesChecked} baza" : "nije prošla proveru",
        k.Outcome.Status == VerificationStatus.Pass,
        k.Candidate.Sql);

    private static Cvor PlanUStablo(RelNode cvor) => cvor switch
    {
        ProjectNode p => new("Project", string.Join(", ", p.Items.Select(SqlWriter.Item)), [PlanUStablo(p.Input)]),
        AggregateNode a => new("Aggregate", $"grupa: {Lista(a.GroupKeys)}", [PlanUStablo(a.Input)]),
        FilterNode f => new("Filter", SqlWriter.Expr(f.Predicate), [PlanUStablo(f.Input)]),
        JoinNode j => new(j.Kind == JoinKind.Left ? "Left join" : "Join", SqlWriter.Expr(j.On), [PlanUStablo(j.Left), PlanUStablo(j.Right)]),
        ScanNode s => new("Scan", SqlWriter.Table(s), []),
        _ => new(cvor.GetType().Name, "", []),
    };

    private static string Lista(IReadOnlyList<Expr> izrazi) =>
        izrazi.Count == 0 ? "nema" : string.Join(", ", izrazi.Select(SqlWriter.Expr));

    public static Tabela Procitaj(SqliteConnection veza, string sql)
    {
        using var komanda = veza.CreateCommand();
        komanda.CommandText = sql;
        using var citac = komanda.ExecuteReader();
        var kolone = Enumerable.Range(0, citac.FieldCount).Select(citac.GetName).ToList();
        var redovi = new List<IReadOnlyList<object?>>();
        while (redovi.Count < NajviseRedova && citac.Read())
            redovi.Add(Enumerable.Range(0, citac.FieldCount).Select(i => citac.IsDBNull(i) ? null : citac.GetValue(i)).ToList());
        return new Tabela(kolone, redovi);
    }
}

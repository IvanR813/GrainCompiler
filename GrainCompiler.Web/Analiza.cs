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
                             IReadOnlyList<string> Koraci, IReadOnlyList<string> Pretpostavke);
public sealed record Popravka(string Strategija, string Opis, string Ishod, bool Prosla, string Sql);
public sealed record Kontraprimer(string Podaci, string Tacno, string Upit);
public sealed record Greska(string Faza, string Poruka);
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
    IReadOnlyList<string>? Napomene = null);

/// Tanak sloj oko GrainCompilerPipeline-a: napravi bazu od korisnikove šeme, pozove Compile i rezultat
/// prepiše u oblik koji app.js ume da nacrta. Ovde nema nikakvog zaključivanja.
public static class Analiza
{
    private const int NajviseRedova = 100;
    private static readonly TimeSpan Rok = TimeSpan.FromSeconds(10);

    public static Odgovor Pokreni(string sema, string sql, bool traziKljuceve)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return new Odgovor(new Greska("Parser", "Upit je prazan."));

        // Svaki zahtev dobija svoju praznu bazu u memoriji.
        using var veza = new SqliteConnection("Data Source=:memory:");
        veza.Open();
        Ogranici(veza);

        try
        {
            Izvrsi(veza, sema);
        }
        catch (SqliteException e)
        {
            return new Odgovor(new Greska("Šema", e.Message));
        }

        try
        {
            var pipeline = new GrainCompilerPipeline(new PipelineOptions { DiscoverKeys = traziKljuceve });
            var rezultat = pipeline.Compile(veza, sql);

            if (rezultat.Error is not null)
            {
                var faza = rezultat.Status == CompileStatus.Unsupported ? "Van podržanog dela" : "Upit nije ispravan";
                return new Odgovor(new Greska(faza, rezultat.Error));
            }

            var izabrana = rezultat.Chosen;
            return new Odgovor(
                Greska: null,
                Presude: rezultat.Verdicts.Select(Prikazi).ToList(),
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
        catch (SqliteException e) when (e.SqliteErrorCode == SQLITE_INTERRUPT)
        {
            return new Odgovor(new Greska("Izvršavanje", $"Prekinuto posle {Rok.TotalSeconds} s. Podaci su verovatno preveliki za demo."));
        }
    }

    // Šemu piše korisnik, pa zabranjujemo pristup drugim fajlovima i prekidamo predug rad.
    private static void Ogranici(SqliteConnection veza)
    {
        sqlite3_limit(veza.Handle, SQLITE_LIMIT_ATTACHED, 0);
        var kraj = DateTime.UtcNow + Rok;
        sqlite3_progress_handler(veza.Handle, 10_000, _ => DateTime.UtcNow > kraj ? 1 : 0, null);
    }

    private static Blok Prikazi(AnalyzedBlock b) => new(
        b.Source.Label,
        b.Output is null ? null
            : b.Output.Keys.Count == 0 ? "bez ključa"
            : b.Output.Keys.Any(k => k.Columns.Count == 0) ? "najviše jedan red"
            : "ključ: " + string.Join(" ili ", b.Output.Keys.Select(k => string.Join(", ", k.Columns))),
        PlanUStablo(b.Plan));

    private static Presuda Prikazi(AggregateVerdict p) => new(
        SqlWriter.Aggregate(p.Aggregate),
        p.Block,
        p.Kind.ToString(),
        p.Explanation,
        p.Steps.Select(s => $"{s.Alias} je određena ključem ({string.Join(", ", s.Key.Columns)}). {string.Join("; ", s.Because)}").ToList(),
        p.Assumptions.Select(s => $"({string.Join(", ", s.Key.Columns)}) je jedinstveno u {s.Alias} " +
                                  (s.Key.Evidence == EvidenceLevel.Observed ? "[viđeno u podacima]" : "[tvrdi korisnik]")).ToList());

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

    private static void Izvrsi(SqliteConnection veza, string sql)
    {
        using var komanda = veza.CreateCommand();
        komanda.CommandText = sql;
        komanda.ExecuteNonQuery();
    }

    private static Tabela Procitaj(SqliteConnection veza, string sql)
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

using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;
using SqlParser;
using static SQLitePCL.raw;

namespace GrainCompiler.Web;

public sealed record Cvor(string Vrsta, string Opis, IReadOnlyList<Cvor> Deca);
public sealed record Tabela(IReadOnlyList<string> Kolone, IReadOnlyList<IReadOnlyList<object?>> Redovi);
public sealed record Presuda(string Agregat, string Vrsta, string Objasnjenje, IReadOnlyList<string> Koraci, IReadOnlyList<Poredjenje> Poredjenja);
public sealed record Greska(string Faza, string Poruka);
public sealed record Odgovor(Greska? Greska, Cvor? Plan = null, IReadOnlyList<Presuda>? Presude = null, Tabela? Rezultat = null);

/// Isti redosled koraka kao u GrainCompiler.Cli: šema, parser, plan, provera upita, presuda, izvršavanje.
/// Razlika je što se ovde rezultat vraća kao podaci, a ne ispisuje.
public static class Analiza
{
    private const int NajviseRedova = 100;
    private static readonly TimeSpan Rok = TimeSpan.FromSeconds(3);

    public static Odgovor Pokreni(string sema, string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return new Odgovor(new Greska("Parser", "Upit je prazan."));

        // Svaki zahtev dobija svoju praznu bazu u memoriji.
        using var veza = new SqliteConnection("Data Source=:memory:");
        veza.Open();
        Ogranici(veza);

        var faza = "Šema";
        try
        {
            Izvrsi(veza, sema);
            var katalog = SchemaCatalog.FromSqlite(veza);

            faza = "Parser";
            var ast = new SqlFrontend().Parse(sql);

            faza = "Plan";
            var plan = new RelNodeBuilder().Build(ast);
            QueryValidator.EnsureValid(veza, sql);

            faza = "Presuda";
            var presude = new HazardDetector().Detect(plan, katalog)
                .Select(p => Prikazi(p, plan, katalog, veza))
                .ToList();

            faza = "Izvršavanje";
            return new Odgovor(null, PlanUStablo(plan), presude, Procitaj(veza, sql));
        }
        catch (SqliteException e) when (e.SqliteErrorCode == SQLITE_INTERRUPT)
        {
            return new Odgovor(new Greska(faza, $"Prekinuto posle {Rok.TotalSeconds} s. Proveri da li podaci rastu bez kraja."));
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or SqliteException or ParserException)
        {
            return new Odgovor(new Greska(e is NotSupportedException ? "Van podržanog dela" : faza, e.Message));
        }
    }

    // Šemu piše korisnik, pa zabranjujemo pristup drugim fajlovima i prekidamo predug upit.
    private static void Ogranici(SqliteConnection veza)
    {
        sqlite3_limit(veza.Handle, SQLITE_LIMIT_ATTACHED, 0);
        var kraj = DateTime.UtcNow + Rok;
        sqlite3_progress_handler(veza.Handle, 10_000, _ => DateTime.UtcNow > kraj ? 1 : 0, null);
    }

    private static Presuda Prikazi(AggregateVerdict p, RelNode plan, SchemaCatalog katalog, SqliteConnection veza) => new(
        $"{p.Aggregate.Kind.ToString().ToUpperInvariant()}({SqlTekst.Izraz(p.Aggregate.Argument)})",
        p.Kind.ToString(),
        p.Explanation,
        p.Steps.Select(s => $"{s.Alias} je određen preko ključa ({string.Join(", ", s.Key.Columns)})").ToList(),
        p.Kind == VerdictKind.Unknown ? [] : Provera.Uporedi(p, plan, katalog, veza));

    private static Cvor PlanUStablo(RelNode cvor) => cvor switch
    {
        ProjectNode p => new("Project", Lista(p.Columns), [PlanUStablo(p.Input)]),
        AggregateNode a => new("Aggregate", $"grupa: {Lista(a.GroupKeys)}", [PlanUStablo(a.Input)]),
        FilterNode f => new("Filter", SqlTekst.Izraz(f.Predicate), [PlanUStablo(f.Input)]),
        JoinNode j => new("Join", SqlTekst.Izraz(j.On), [PlanUStablo(j.Left), PlanUStablo(j.Right)]),
        ScanNode s => new("Scan", s.Alias is null ? s.TableName : $"{s.TableName} {s.Alias}", []),
        _ => new(cvor.GetType().Name, "", []),
    };

    private static string Lista(IReadOnlyList<Expr> izrazi) =>
        izrazi.Count == 0 ? "nema" : string.Join(", ", izrazi.Select(SqlTekst.Izraz));

    private static void Izvrsi(SqliteConnection veza, string sql)
    {
        using var komanda = veza.CreateCommand();
        komanda.CommandText = sql;
        komanda.ExecuteNonQuery();
    }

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

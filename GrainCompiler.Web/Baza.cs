using System.Text.RegularExpressions;
using GrainCompiler.Core.Catalog;
using Microsoft.Data.Sqlite;
using static SQLitePCL.raw;

namespace GrainCompiler.Web;

/// <param name="Podaci">Prvih nekoliko redova, da se odmah vidi šta je uneto.</param>
public sealed record OpisTabele(string Naziv, IReadOnlyList<string> Kljuc, IReadOnlyList<string> Kolone, long BrojRedova, Tabela Podaci);
public sealed record OdgovorBaze(Greska? Greska, IReadOnlyList<OpisTabele> Tabele);

/// <summary>
/// Privremena baza u memoriji. Pravi se iznova za svaki zahtev: prvo naredbe iz dela "Tabele", pa iz dela "Podaci".
/// Zato na serveru ništa ne ostaje, a isti tekst uvek daje istu bazu.
/// </summary>
public static class Baza
{
    private const int RedovaZaPrikaz = 20;
    private static readonly TimeSpan Rok = TimeSpan.FromSeconds(10);
    private static readonly Regex PrazninaIKomentari = new(@"\G(?:\s+|--[^\n]*|/\*.*?\*/)*", RegexOptions.Singleline);

    private static readonly Regex AutomatskiBroj = new(@"(?<=\bCREATE\s+TABLE\b[^;']*)\b(?:AUTO_INCREMENT|IDENTITY|SERIAL)\b", RegexOptions.IgnoreCase);

    public static SqliteConnection Otvori()
    {
        var veza = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        veza.Open();

        // Naredbe piše korisnik, pa se zabranjuje pristup drugim fajlovima i prekida predug rad.
        sqlite3_limit(veza.Handle, SQLITE_LIMIT_ATTACHED, 0);
        var kraj = DateTime.UtcNow + Rok;
        sqlite3_progress_handler(veza.Handle, 10_000, _ => DateTime.UtcNow > kraj ? 1 : 0, null);
        return veza;
    }

    /// Vraća null ako su sve naredbe prošle, inače grešku sa mestom prve naredbe koja nije.
    public static Greska? Popuni(SqliteConnection veza, string tabele, string podaci) =>
        Izvrsi(veza, tabele, "sema") ?? Izvrsi(veza, podaci, "podaci");

    public static OdgovorBaze Napravi(string tabele, string podaci)
    {
        using var veza = Otvori();
        if (Popuni(veza, tabele, podaci) is { } greska) return new OdgovorBaze(greska, []);
        try
        {
            return new OdgovorBaze(null, Opisi(veza));
        }
        catch (SqliteException e) when (e.SqliteErrorCode == SQLITE_INTERRUPT)
        {
            return new OdgovorBaze(Prekinuto(), []);
        }
    }

    public static IReadOnlyList<OpisTabele> Opisi(SqliteConnection veza) =>
        SchemaCatalog.FromSqlite(veza).Tables.Values.Select(t =>
        {
            var ime = "\"" + t.Name.Replace("\"", "\"\"") + "\"";
            var broj = Convert.ToInt64(Analiza.Procitaj(veza, $"SELECT COUNT(*) FROM {ime}").Redovi[0][0]);
            return new OpisTabele(t.Name, t.PrimaryKey, t.Columns.Select(c => c.Name).ToList(), broj,
                                  Analiza.Procitaj(veza, $"SELECT * FROM {ime} LIMIT {RedovaZaPrikaz}"));
        }).ToList();

    public static Greska Prekinuto() =>
        new("prekinuto", "Analiza je prekinuta", $"Prekinuto posle {Rok.TotalSeconds} s. Podaci su verovatno preveliki za demo.");

    /// Naredbe idu jedna po jedna, da bi se znalo koja nije prošla. Gde se naredba završava kaže sam SQLite (ostatak).
    private static Greska? Izvrsi(SqliteConnection veza, string skripta, string gde)
    {
        var od = 0;
        while (true)
        {
            od = PrazninaIKomentari.Match(skripta, od) is { } m ? m.Index + m.Length : od;
            if (od >= skripta.Length) return null;

            // SQLite ove reči prihvati kao deo naziva tipa, a id posle ostane NULL. Zato se zaustavljaju pre izvršavanja.
            if (AutomatskiBroj.Match(skripta, od, KrajNaredbe(skripta, od) - od) is { Success: true } auto)
                return new Greska("baza", $"Naredba u {Red(skripta, od)}. redu ne radi u SQLite-u", $"{auto.Value.ToUpperInvariant()} ovde ne dodeljuje broj.")
                {
                    Gde = gde,
                    Mesto = new Raspon(auto.Index, auto.Index + auto.Length),
                    Savet = "Za automatski broj napiši: id INTEGER PRIMARY KEY."
                };

            var kod = sqlite3_prepare_v2(veza.Handle, skripta[od..], out var naredba, out var ostatak);
            var kraj = kod == SQLITE_OK ? skripta.Length - (ostatak?.Length ?? 0) : KrajNaredbe(skripta, od);
            using (naredba)
            {
                if (kod == SQLITE_OK && naredba is { IsInvalid: false })
                {
                    do kod = sqlite3_step(naredba); while (kod == SQLITE_ROW);
                    if (kod == SQLITE_DONE) kod = SQLITE_OK;
                }

                if (kod != SQLITE_OK)
                {
                    if (kod == SQLITE_INTERRUPT) return Prekinuto();
                    var poruka = sqlite3_errmsg(veza.Handle).utf8_to_string();
                    return new Greska("baza", $"Naredba u {Red(skripta, od)}. redu nije prošla", poruka)
                    {
                        Gde = gde,
                        Mesto = new Raspon(od, kraj),
                        Savet = Savet(poruka, skripta[od..kraj])
                    };
                }
            }
            if (kraj <= od) return null;
            od = kraj;
        }
    }

    private static int Red(string skripta, int mesto) => skripta[..mesto].Count(c => c == '\n') + 1;

    private static int KrajNaredbe(string skripta, int od)
    {
        var tacka = skripta.IndexOf(';', od);
        return tacka < 0 ? skripta.TrimEnd().Length : tacka + 1;
    }

    // Studenti najčešće nalepe skriptu pisanu za MySQL ili SQL Server.
    private static string? Savet(string poruka, string naredba)
    {
        bool Ima(string obrazac) => Regex.IsMatch(naredba, obrazac, RegexOptions.IgnoreCase);

        if (Ima(@"^\s*(USE|GO|CREATE\s+DATABASE|DROP\s+DATABASE)\b") || Ima(@"\bENGINE\s*=") || Ima(@"\bENUM\s*\("))
            return "Demo koristi SQLite. Baza je već otvorena, pa izbaci CREATE DATABASE, USE, GO i ENGINE, a umesto ENUM upotrebi TEXT.";
        if (poruka.Contains("FOREIGN KEY constraint failed"))
            return "Red pokazuje na red koji ne postoji. Prvo unesi redove tabele na koju strani ključ pokazuje.";
        if (poruka.StartsWith("no such table"))
            return "Tabela mora prvo da se napravi u delu Tabele.";
        return null;
    }
}

using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Web;

/// Grupa, zbir koji upit vraća i zbir kad svaki red mere uđe u grupu najviše jednom.
public sealed record Poredjenje(string Grupa, object? Upit, object? BezPonavljanja);

/// Presuda je zaključak iz šeme, a ovo je dokaz na podacima.
/// SELECT DISTINCT (grupa, rowid mere) izbaci ponovljene redove, pa se zbir računa nad ostatkom.
public static class Provera
{
    public static IReadOnlyList<Poredjenje> Uporedi(AggregateVerdict presuda, RelNode plan, SchemaCatalog katalog, SqliteConnection veza)
    {
        var agregat = Nadji(plan);
        if (agregat is null || presuda.Aggregate.Argument is not ColumnRef argument) return [];
        if (QueryFacts.From(agregat.Input, katalog).Resolve(argument) is not { } mera) return [];

        var kljucevi = agregat.GroupKeys.Select(SqlTekst.Izraz).ToList();
        var izvor = SqlTekst.Izvor(agregat.Input);
        var kolona = SqlTekst.Izraz(mera);
        var red = SqlTekst.Izraz(new ColumnRef { Table = mera.Table, Column = "rowid" });

        var imena = kljucevi.Select((_, i) => $"k{i}").ToList();
        var unutra = string.Join(", ", kljucevi.Zip(imena, (k, ime) => $"{k} AS {ime}").Append($"{red} AS red").Append($"{kolona} AS mera"));
        var grupa = imena.Count == 0 ? "" : $" GROUP BY {string.Join(", ", imena)} ORDER BY {string.Join(", ", imena)}";
        var izlaz = string.Join(", ", imena.Append(Funkcija(presuda.Aggregate)));

        try
        {
            var sa = Analiza.Procitaj(veza, $"SELECT {izlaz} FROM (SELECT {unutra} FROM {izvor}){grupa}").Redovi;
            var bez = Analiza.Procitaj(veza, $"SELECT {izlaz} FROM (SELECT DISTINCT {unutra} FROM {izvor}){grupa}").Redovi;
            return sa.Zip(bez, (a, b) => new Poredjenje(string.Join(", ", a.SkipLast(1).Select(v => v ?? "NULL")), a[^1], b[^1])).ToList();
        }
        catch (SqliteException)
        {
            return [];   // npr. tabela WITHOUT ROWID: presuda i dalje važi, samo nema dokaza na podacima
        }
    }

    private static string Funkcija(AggregateExpr a)
    {
        var mera = a.Distinct || a.Kind is AggregateKind.CountDistinct or AggregateKind.AvgDistinct ? "DISTINCT mera" : "mera";
        return a.Kind switch
        {
            AggregateKind.CountExpr or AggregateKind.CountDistinct => $"COUNT({mera})",
            AggregateKind.Avg or AggregateKind.AvgDistinct => $"AVG({mera})",
            AggregateKind.Min => "MIN(mera)",
            AggregateKind.Max => "MAX(mera)",
            _ => $"SUM({mera})",
        };
    }

    private static AggregateNode? Nadji(RelNode cvor) => cvor switch
    {
        AggregateNode a => a,
        ProjectNode p => Nadji(p.Input),
        _ => null,
    };
}

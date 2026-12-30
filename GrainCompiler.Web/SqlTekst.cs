using System.Globalization;
using GrainCompiler.Core.Ir;

namespace GrainCompiler.Web;

/// Pretvara delove plana nazad u SQL. Služi i za prikaz i za kontrolne upite.
public static class SqlTekst
{
    public static string Izraz(Expr? izraz) => izraz switch
    {
        null => "*",
        ColumnRef k => k.Table is null ? Ime(k.Column) : $"{Ime(k.Table)}.{Ime(k.Column)}",
        Literal { Value: double broj } => broj.ToString("R", CultureInfo.InvariantCulture),
        Literal l => $"'{l.Value.ToString()!.Replace("'", "''")}'",
        Comparison c => $"{Izraz(c.Left)} {c.Op} {Izraz(c.Right)}",
        Conjunction c => string.Join(" AND ", c.Items.Select(Izraz)),
        OpaquePredicate o => $"({o.Sql})",
        _ => throw new NotSupportedException($"Nema SQL oblika za {izraz.GetType().Name}."),
    };

    /// FROM, JOIN i WHERE deo upita. Filter je uvek iznad svih JOIN-ova, pa njegov uslov ide u WHERE.
    public static string Izvor(RelNode cvor) => cvor switch
    {
        ScanNode s => s.Alias is null ? Ime(s.TableName) : $"{Ime(s.TableName)} {Ime(s.Alias)}",
        JoinNode j => $"{Izvor(j.Left)} {(j.Kind == JoinKind.Left ? "LEFT JOIN" : "JOIN")} {Izvor(j.Right)} ON {Izraz(j.On)}",
        FilterNode f => $"{Izvor(f.Input)} WHERE {Izraz(f.Predicate)}",
        _ => throw new NotSupportedException($"{cvor.GetType().Name} ne može u FROM."),
    };

    // Obična imena ostaju čitljiva, a ostala idu pod navodnike.
    private static string Ime(string ime) =>
        ime.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && !char.IsDigit(ime[0]) && !Rezervisane.Contains(ime)
            ? ime
            : $"\"{ime.Replace("\"", "\"\"")}\"";

    private static readonly HashSet<string> Rezervisane =
        new(["order", "group", "select", "from", "where", "table", "index", "join", "on", "and", "or", "values", "to", "set", "by"],
            StringComparer.OrdinalIgnoreCase);
}

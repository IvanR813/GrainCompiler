using System.Text.RegularExpressions;

namespace GrainCompiler.Web;

/// Deo teksta upita: od znaka Od (uključen) do znaka Do (isključen).
public sealed record Raspon(int Od, int Do);

/// <summary>
/// Nalazi u tekstu upita spoj koji uvodi zadatu tabelu, da bi editor mogao da ga označi:
///
///   ... JOIN order_items i ON i.order_id = o.id GROUP BY ...
///       └──────────── alias "i" ─────────────┘
///
/// Parser ne čuva pozicije u tekstu, pa se ovde čitaju samo reči i zagrade. Ako isti alias postoji na više mesta,
/// ne vraća se ništa: bolje bez oznake nego pogrešna oznaka.
/// </summary>
public static class OznakaUSqlu
{
    private static readonly Regex Delovi = new(
        """--[^\n]*|/\*.*?\*/|'(?:[^']|'')*'|"(?:[^"]|"")*"|`[^`]*`|\[[^\]]*\]|[\p{L}_][\p{L}\p{N}_$]*|\d+(?:\.\d+)?|\S""",
        RegexOptions.Singleline);

    private static readonly HashSet<string> KrajSpoja = new(StringComparer.OrdinalIgnoreCase)
        { "JOIN", "LEFT", "INNER", "CROSS", "NATURAL", "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "UNION", "INTERSECT", "EXCEPT" };

    private static readonly HashSet<string> PosleTabele = new(KrajSpoja, StringComparer.OrdinalIgnoreCase) { "ON", "USING" };

    private sealed record Rec(string Tekst, int Od, int Do, int Dubina);

    public static Raspon? Spoj(string sql, string alias)
    {
        var reci = Procitaj(sql);
        var nadjeno = new List<Raspon>();

        for (var i = 0; i < reci.Count; i++)
        {
            var jeJoin = Je(reci[i], "JOIN");
            if (!jeJoin && !Je(reci[i], "FROM")) continue;

            // Tabela, ili ceo podupit u zagradi.
            var kraj = i + 1;
            if (kraj >= reci.Count) break;
            if (reci[kraj].Tekst == "(")
                kraj = reci.FindIndex(kraj + 1, r => r.Tekst == ")" && r.Dubina == reci[i].Dubina + 1);
            if (kraj < 0) continue;

            var ime = reci[kraj].Tekst == ")" ? "" : Ime(reci[kraj].Tekst);
            var sledeci = kraj + 1;
            if (sledeci < reci.Count && Je(reci[sledeci], "AS")) sledeci++;
            if (sledeci < reci.Count && !PosleTabele.Contains(reci[sledeci].Tekst) && Ime(reci[sledeci].Tekst) is { Length: > 0 } dato)
            {
                ime = dato;
                kraj = sledeci;
            }
            if (!string.Equals(ime, alias, StringComparison.OrdinalIgnoreCase)) continue;

            var pocetak = i;
            if (jeJoin)
            {
                while (pocetak > 0 && (Je(reci[pocetak - 1], "INNER") || Je(reci[pocetak - 1], "LEFT") || Je(reci[pocetak - 1], "OUTER"))) pocetak--;
                // ON uslov traje do sledeće reči koja počinje nov deo upita na istoj dubini.
                while (kraj + 1 < reci.Count && reci[kraj + 1] is var r && r.Tekst != ";"
                       && !(r.Dubina == reci[i].Dubina && (KrajSpoja.Contains(r.Tekst) || r.Tekst == ")"))) kraj++;
            }
            nadjeno.Add(new Raspon(reci[pocetak].Od, reci[kraj].Do));
        }
        return nadjeno.Count == 1 ? nadjeno[0] : null;
    }

    private static List<Rec> Procitaj(string sql)
    {
        var reci = new List<Rec>();
        var dubina = 0;
        foreach (Match m in Delovi.Matches(sql))
        {
            if (m.Value.StartsWith("--") || m.Value.StartsWith("/*")) continue;
            if (m.Value == "(") dubina++;
            // Obe zagrade nose istu dubinu: onu koja je važila unutar njih.
            reci.Add(new Rec(m.Value, m.Index, m.Index + m.Length, dubina));
            if (m.Value == ")") dubina--;
        }
        return reci;
    }

    private static bool Je(Rec rec, string kljucna) => string.Equals(rec.Tekst, kljucna, StringComparison.OrdinalIgnoreCase);

    private static string Ime(string tekst) => tekst[0] switch
    {
        '"' => tekst[1..^1].Replace("\"\"", "\""),
        '`' or '[' => tekst[1..^1],
        _ => char.IsLetter(tekst[0]) || tekst[0] == '_' ? tekst : ""
    };
}

using System;

namespace GrainCompiler.Core.Frontend
{
    /// <summary>
    /// Pretvara sirov tekst imena tabele iz parsera u čist naziv (problem 9, deo u builder-u).
    ///
    /// ODLUKA: samo SKIDAMO navodnike ("t", `t`, [t]) i NE menjamo velika/mala slova.
    /// Razlog: izvorni zapis treba da preživi do explain-a i codegen-a (Korak 9, 11);
    /// poređenje bez razlike u slovima rade analyzer i katalog (SQLite ionako ne
    /// razlikuje slova u imenima).
    ///
    /// Kvalifikovana imena (main.customer) se glasno odbijaju: V1 ima jedan šema-prostor.
    /// </summary>
    internal static class SqlIdentifier
    {
        public static string FromObjectName(string raw)
        {
            var s = raw.Trim();

            if (s.Length >= 2)
            {
                var (open, close) = s[0] switch
                {
                    '"' => ('"', '"'),
                    '`' => ('`', '`'),
                    '[' => ('[', ']'),
                    _ => ('\0', '\0')
                };

                if (open != '\0' && s[^1] == close)
                {
                    var inner = s[1..^1];
                    // dupli navodnik ("") je escape; sve ostalo unutra znači da je ime kvalifikovano
                    var withoutEscapes = open == close ? inner.Replace(new string(open, 2), "") : inner;

                    if (withoutEscapes.Contains(open) || withoutEscapes.Contains(close))
                        throw Qualified(raw);

                    return open == close ? inner.Replace(new string(open, 2), open.ToString()) : inner;
                }
            }

            if (s.Contains('.')) throw Qualified(raw);
            return s;
        }

        private static NotSupportedException Qualified(string raw) =>
            new($"Ime tabele '{raw}' je kvalifikovano (šema.tabela) ili neispravno — V1 podržava samo proste nazive tabela.");
    }
}
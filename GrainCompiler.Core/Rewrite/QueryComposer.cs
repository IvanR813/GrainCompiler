using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;

namespace GrainCompiler.Core.Rewrite
{
    /// <summary>
    /// Sastavlja ceo upit od blokova. Za svaki blok pozivalac daje SQL: originalan ili popravljen.
    /// </summary>
    public static class QueryComposer
    {
        /// <param name="forCheck">
        /// true = upit za poređenje sa tačnim rezultatom (bez ORDER BY/LIMIT, sa kolonama za sortiranje);
        /// false = upit koji se daje korisniku.
        /// </param>
        public static string Compose(IReadOnlyList<AnalyzedBlock> blocks, Func<AnalyzedBlock, string> sqlOf, bool forCheck)
        {
            var mainBlock = blocks[^1];   // [^1] je poslednji element: glavni upit
            var presentation = forCheck ? null : mainBlock.Source.Presentation;

            // Skrivene kolone postoje samo u glavnom bloku bez agregata, a takav se nikad ne popravlja: piše se iz plana.
            var main = presentation is { HiddenColumns: > 0 } ? SqlWriter.Query(WithoutHidden(mainBlock)) : sqlOf(mainBlock);
            var suffix = presentation is null ? "" : "\n" + presentation.Suffix;
            return With(blocks.SkipLast(1).ToList(), sqlOf, main) + suffix;
        }

        /// "WITH a AS (...), b AS (...)" pa zadati upit. Bez blokova vraća upit nepromenjen.
        public static string With(IReadOnlyList<AnalyzedBlock> blocks, Func<AnalyzedBlock, string> sqlOf, string main)
        {
            if (blocks.Count == 0) return main;

            var parts = blocks.Select(b => $"{SqlWriter.Name(b.Name)} AS (\n{Indent(sqlOf(b))}\n)");
            // Popravka glavnog upita može i sama da počinje sa WITH, a "WITH ... WITH ..." nije ispravan SQL.
            if (main.StartsWith("WITH ", StringComparison.Ordinal))
                main = $"SELECT * FROM (\n{Indent(main)}\n)";
            return "WITH " + string.Join(",\n", parts) + "\n" + main;
        }

        private static ProjectNode WithoutHidden(AnalyzedBlock block)
        {
            var project = (ProjectNode)block.Plan;
            return new ProjectNode
            {
                Input = project.Input,
                Items = project.Items.Take(project.Items.Count - block.Source.Presentation!.HiddenColumns).ToList()
            };
        }

        private static string Indent(string text) => "  " + text.Replace("\n", "\n  ");
    }
}

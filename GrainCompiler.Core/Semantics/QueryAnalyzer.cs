using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>Blok posle analize. Catalog sadrži prave tabele i rezultate svih RANIJIH blokova.</summary>
    /// <param name="Output">Rezultat bloka kao tabela; null za glavni upit, jer ga niko ne čita.</param>
    public sealed record AnalyzedBlock(QueryBlock Source, RelNode Plan, SchemaCatalog Catalog,
                                       IReadOnlyList<AggregateVerdict> Verdicts, TableInfo? Output)
    {
        public string Name => Source.Name;
        public bool HasFanOut => Verdicts.Any(v => v.Kind == VerdictKind.FanOut);
    }

    /// <summary>
    /// Vodi ceo upit kroz analizu, blok po blok: plan → presude → rezultat bloka kao tabela u katalogu.
    /// Sledeći blok u katalogu vidi taj rezultat i ne zna da nije prava tabela.
    /// </summary>
    public static class QueryAnalyzer
    {
        public static IReadOnlyList<AnalyzedBlock> Analyze(SqlParser.Ast.Statement statement, SchemaCatalog baseCatalog)
        {
            var result = new List<AnalyzedBlock>();
            var catalog = baseCatalog;

            foreach (var block in BlockSplitter.Split(statement).SelectMany(b => Shape(b)))
            {
                var plan = NameOutputs(new RelNodeBuilder().Build(block.Statement), block);
                var verdicts = new HazardDetector().Detect(plan, catalog)
                    .Select(v => v with { Block = block.Label })
                    .ToList();

                var output = block.IsMain ? null : DerivedTable.Infer(block.Name, plan, catalog);
                result.Add(new AnalyzedBlock(block, plan, catalog, verdicts, output));

                if (output is not null)
                {
                    // SQLite bi ovde uzeo WITH deo umesto tabele. To je retko i zbunjujuće, pa se odbija.
                    if (catalog.Tables.ContainsKey(block.Name))
                        throw new NotSupportedException($"WITH deo '{block.Name}' ima isto ime kao tabela u bazi.");
                    catalog = catalog.With(output);
                }
            }
            return result;

            // SelectMany je lenj: Shape se zove tek kad petlja stigne do tog bloka, a tada su svi raniji već u katalogu.
            IReadOnlyList<QueryBlock> Shape(QueryBlock block) => BlockShaper.Shape(block, catalog);
        }

        /// <summary>
        /// Svakoj izlaznoj koloni daje ime. Bitno je iz dva razloga: sledeći blok je čita po imenu, a
        /// popravka mora da vrati iste kolone (u popravci "c.id" postaje "groups.g0", pa bi se ime izgubilo).
        /// </summary>
        private static ProjectNode NameOutputs(RelNode plan, QueryBlock block)
        {
            var project = (ProjectNode)plan;
            var names = block.ColumnNames;
            if (names is not null && names.Count != project.Items.Count)
                throw new NotSupportedException($"{block.Label}: naveden je pogrešan broj imena kolona.");

            var items = new List<OutputItem>();
            for (var i = 0; i < project.Items.Count; i++)
            {
                var item = project.Items[i];
                var name = names?[i] ?? item.Alias ?? ((item as ExprOutput)?.Expr as ColumnRef)?.Column;
                if (name is null && !block.IsMain)
                    throw new NotSupportedException($"{block.Label}: kolona {i + 1} nema ime. Dodaj AS, da bi mogla da se koristi van bloka.");

                items.Add(item switch
                {
                    ExprOutput e => new ExprOutput { Expr = e.Expr, Alias = name },
                    AggregateOutput a => new AggregateOutput { Aggregate = a.Aggregate, Alias = name },
                    _ => throw new NotSupportedException(item.GetType().Name)
                });
            }
            return new ProjectNode { Input = project.Input, Items = items };
        }
    }
}

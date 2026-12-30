using System;
using System.Collections.Generic;
using GrainCompiler.Core.Ir;
using SqlParser.Ast;

namespace GrainCompiler.Core.Frontend
{
    public sealed partial class RelNodeBuilder
    {
        /// <summary>
        /// "Otpakuje" SELECT listu u parove (izraz, alias), redom kojim su napisani. Stavka sa AS i bez AS
        /// daju isti izraz (problem 10). Sve što nije izraz (SELECT *, t.*) glasno pada.
        /// </summary>
        public static List<(Expression Expression, string? Alias)> UnwrapProjection(IReadOnlyList<SelectItem> projection)
        {
            var items = new List<(Expression, string?)>();

            foreach (var item in projection)
            {
                switch (item)
                {
                    case SelectItem.UnnamedExpression(var expr):
                        items.Add((expr, null));
                        break;
                    case SelectItem.ExpressionWithAlias(var expr, var alias):
                        items.Add((expr, alias.Value));
                        break;
                    default:
                        throw new NotSupportedException($"Projection stavka tipa '{item.GetType().Name}' je van podržanog §3.1 fragmenta " +
                            "(V1 podržava samo obične kolone i podržane agregatne funkcije u SELECT listi).");
                }
            }

            return items;
        }

        /// <summary>
        /// Pravi ProjectNode koji čuva SVE stavke redom, sa aliasima (P10). Funkcije su već pretvorene u
        /// AggregateExpr (lista <paramref name="aggregates"/> je istim redom), pa se ovde samo uparuju.
        /// </summary>
        private static ProjectNode BuildProjection(
            RelNode input,
            List<(Expression Expression, string? Alias)> selectItems,
            List<AggregateExpr> aggregates)
        {
            var items = new List<OutputItem>();
            var nextAggregate = 0;

            foreach (var (expression, alias) in selectItems)
            {
                if (ExpressionRewriter.IsAggregate(expression))
                {
                    items.Add(new AggregateOutput { Aggregate = aggregates[nextAggregate], Alias = alias });
                    nextAggregate++;
                }
                else
                {
                    items.Add(new ExprOutput { Expr = BuildMeasure(expression), Alias = alias });
                }
            }

            return new ProjectNode { Input = input, Items = items };
        }
    }
}

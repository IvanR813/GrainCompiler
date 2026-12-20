using System;
using System.Collections.Generic;
using GrainCompiler.Core.Ir;
using SqlParser.Ast;

namespace GrainCompiler.Core.Frontend
{
    public sealed partial class RelNodeBuilder
    {
        /// <summary>
        /// Jedno mesto koje "otpakuje" SELECT listu u izraze: stavka sa AS i bez AS
        /// daju isti izraz (problem 10 — ranije je Build() gledao samo stavke bez imena,
        /// pa je SUM(x) AS total nestajao). Sve što nije izraz (SELECT *, t.*) glasno pada.
        ///
        /// NAPOMENA (problem 11, za Korak 9): alias i redosled stavki se ovde gube;
        /// to se rešava tek u Koraku 9.
        /// </summary>
        private static List<Expression> UnwrapProjection(IReadOnlyList<SelectItem> projection)
        {
            var expressions = new List<Expression>();

            foreach (var item in projection)
            {
                switch (item)
                {
                    case SelectItem.UnnamedExpression(var expr):
                        expressions.Add(expr);
                        break;
                    case SelectItem.ExpressionWithAlias(var expr, _):
                        expressions.Add(expr);
                        break;
                    default:
                        throw new NotSupportedException($"Projection stavka tipa '{item.GetType().Name}' je van podržanog §3.1 fragmenta " +
                            "(V1 podržava samo obične kolone i podržane agregatne funkcije u SELECT listi).");
                }
            }

            return expressions;
        }

        /// <summary>
        /// ProjectNode čuva SAMO obične (neagregatne) kolone; agregati su u AggregateNode.Aggregates
        /// (Expr nema slučaj za "izlaz agregata" — §5 specifikacije). Funkcije se ovde preskaču
        /// bezbedno jer ih je Build() već prosledio BuildAggregate-u, koji baca grešku za sve što
        /// nije podržani agregat.
        /// </summary>
        private ProjectNode BuildProjection(RelNode input, IReadOnlyList<Expression> selectExpressions)
        {
            var columns = new List<Expr>();

            foreach (var expression in selectExpressions)
            {
                if (expression is Expression.Function)
                    continue;

                columns.Add(BuildExpr(expression));
            }

            return new ProjectNode
            {
                Input = input,
                Columns = columns
            };
        }
    }
}
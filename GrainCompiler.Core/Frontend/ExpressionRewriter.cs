using SqlParser;
using SqlParser.Ast;

namespace GrainCompiler.Core.Frontend
{
    /// <summary>
    /// Pravi kopiju AST izraza u kojoj su neki delovi zamenjeni. Original se ne menja.
    ///
    ///   SUM(o.amount) * 100.0 / COUNT(o.id)   →   a0 * 100.0 / a1
    ///
    /// Funkcija "replace" se prvo pita za ceo izraz. Ako vrati zamenu, ona se koristi i dublje se ne ide;
    /// ako vrati null, silazi se u delove izraza.
    /// </summary>
    public static class ExpressionRewriter
    {
        public static Expression Rewrite(Expression expression, Func<Expression, Expression?> replace)
        {
            if (replace(expression) is { } replacement) return replacement;

            Expression R(Expression e) => Rewrite(e, replace);
            Sequence<Expression> All(Sequence<Expression> list) => new(list.Select(R));

            // "x with { Left = ... }" pravi kopiju zapisa (record) kojoj je promenjeno samo navedeno polje.
            return expression switch
            {
                Expression.LiteralValue => expression,
                Expression.Nested e => e with { Expression = R(e.Expression) },
                Expression.BinaryOp e => e with { Left = R(e.Left), Right = R(e.Right) },
                Expression.UnaryOp e => e with { Expression = R(e.Expression) },
                Expression.Cast e => e with { Expression = R(e.Expression) },
                Expression.IsNull e => e with { Expression = R(e.Expression) },
                Expression.IsNotNull e => e with { Expression = R(e.Expression) },
                Expression.Between e => e with { Expression = R(e.Expression), Low = R(e.Low), High = R(e.High) },
                Expression.InList e => e with { Expression = R(e.Expression), List = All(e.List) },
                Expression.Like e => e with { Expression = e.Expression is null ? null : R(e.Expression), Pattern = R(e.Pattern) },
                Expression.Case e => e with
                {
                    Operand = e.Operand is null ? null : R(e.Operand),
                    Conditions = All(e.Conditions),
                    Results = All(e.Results),
                    ElseResult = e.ElseResult is null ? null : R(e.ElseResult)
                },
                Expression.Function { Over: null, Filter: null, Args: FunctionArguments.List args } e =>
                    Function(e, (args.ArgumentList.Args ?? []).Select(a =>
                        a is FunctionArg.Unnamed { FunctionArgExpression: FunctionArgExpression.FunctionExpression f }
                            ? R(f.Expression)
                            : throw Unsupported(e))),
                // Sve ostalo pada glasno. Tiho vraćanje nepromenjenog izraza bi ostavilo u njemu staru kolonu.
                _ => throw Unsupported(expression)
            };
        }

        /// SqlParserCS ne dozvoljava da se argumenti funkcije postave spolja, pa novi poziv dobijamo parsiranjem.
        private static Expression Function(Expression.Function original, IEnumerable<Expression> arguments)
        {
            var sql = $"SELECT {original.Name}({string.Join(", ", arguments.Select(a => a.ToSql()))})";
            var select = (Statement.Select)new SqlFrontend().Parse(sql);
            var item = ((SetExpression.SelectExpression)select.Query.Body).Select.Projection[0];
            return ((SelectItem.UnnamedExpression)item).Expression;
        }

        /// Da li se u izrazu, na bilo kojoj dubini, nalazi agregatna funkcija.
        public static bool HasAggregate(Expression? expression) =>
            expression is not null && AllOf(expression).Any(IsAggregate);

        /// <summary>
        /// MIN i MAX su agregati samo sa jednim argumentom: MAX(a, b) u SQLite-u je obična funkcija nad jednim redom.
        /// </summary>
        public static bool IsAggregate(Expression expression)
        {
            if (expression is not Expression.Function { Over: null } function) return false;
            var argumentCount = (function.Args as FunctionArguments.List)?.ArgumentList.Args?.Count ?? 0;
            return function.Name.ToString().ToUpperInvariant() switch
            {
                "SUM" or "COUNT" or "AVG" or "TOTAL" or "GROUP_CONCAT" or "STRING_AGG" => true,
                "MIN" or "MAX" => argumentCount == 1,
                _ => false
            };
        }

        /// <summary>
        /// Izraz i svi njegovi delovi, na bilo kojoj dubini.
        ///
        /// Stablo obilazi parser (Visitor), ali SqlParserCS 0.6.5 NE ulazi u argumente funkcija: za ROUND(SUM(x), 2)
        /// javi samo ROUND. Zato u njih ulazimo sami. Bez toga bi SUM ostao neprimećen, a upit proglašen bezbednim.
        /// </summary>
        public static IReadOnlyList<Expression> AllOf(Expression expression)
        {
            var collector = new Collector();
            ((IElement)expression).Visit(collector);
            return collector.Found;
        }

        private sealed class Collector : Visitor
        {
            public List<Expression> Found { get; } = [];

            public override ControlFlow PreVisitExpression(Expression expression)
            {
                Found.Add(expression);
                if (expression is Expression.Function { Args: FunctionArguments.List args })
                {
                    foreach (var argument in args.ArgumentList.Args ?? [])
                        if (argument is FunctionArg.Unnamed { FunctionArgExpression: FunctionArgExpression.FunctionExpression f })
                            ((IElement)f.Expression).Visit(this);
                }
                return ControlFlow.Continue;
            }
        }

        private static NotSupportedException Unsupported(Expression e) => new($"Izraz nije podržan nad agregatima: {e.ToSql()}");
    }
}

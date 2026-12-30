using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SqlParser;
using SqlParser.Ast;
using GrainCompiler.Core.Ir;

namespace GrainCompiler.Core.Frontend
{
    public sealed partial class RelNodeBuilder
    {
        public RelNode Build(Statement statement)
        {
            if (statement is not Statement.Select select)
                throw new NotSupportedException($"Podržan je samo SELECT, dobijeno: {statement.GetType().Name}");

            if (select.Query.Body is not SetExpression.SelectExpression selectExpression)
                throw new NotSupportedException($"Podržan je samo SELECT (bez UNION/INTERSECT), dobijeno: {select.Query.Body.GetType().Name}");

            var sqlSelect = selectExpression.Select;

            // Problem 12: PRVO - pre bilo čega što gradi plan. Klauza koju ne čitamo ne sme
            // da nestane tiho; alat bi inače analizirao drugi upit od onog koji je napisan.
            // ⚠ Imena polja zavise od verzije SqlParserCS - proveri IntelliSense-om (vidi
            // napomenu u napredak-runde-3-4.md). Ako neko ime ne postoji, obriši tu liniju.
            RejectUnsupportedClauses(
            new (string, object?)[]
            {
                ("WITH", select.Query.With),   // BlockSplitter ga je već rastavio; ovde ga više ne sme biti
                ("TOP", sqlSelect.Top),
                ("INTO", sqlSelect.Into),
                ("HAVING", sqlSelect.Having),
                ("QUALIFY", sqlSelect.QualifyBy),
                ("ORDER BY", select.Query.OrderBy),
                ("LIMIT", select.Query.Limit),
                ("OFFSET", select.Query.Offset),
                ("FETCH", select.Query.Fetch)
            });
            var plan = BuildInput(sqlSelect);

            // 4. GROUP BY i agregati (problem 10)
            // Agregate skupljamo iz OBE vrste SELECT stavki (sa i bez AS), a AggregateNode
            // pravimo kad god postoji GROUP BY ILI bar jedan agregat (SELECT SUM(x) FROM ...
            // je agregat sa praznom listom ključeva = jedan red).
            var selectItems = UnwrapProjection(sqlSelect.Projection);

            // Agregati se prave JEDNOM; ProjectNode posle pokazuje na iste objekte.
            var aggregates = new List<AggregateExpr>();
            foreach (var item in selectItems)
            {
                if (item.Expression is Expression.Function function && ExpressionRewriter.IsAggregate(function))
                    aggregates.Add(BuildAggregate(function));
            }

            var groupKeys = BuildGroupKeys(sqlSelect.GroupBy, out var hasGroupBy);

            if (sqlSelect.Distinct is not null)
            {
                // SELECT DISTINCT a, b znači isto što i SELECT a, b ... GROUP BY a, b.
                if (sqlSelect.Distinct is not DistinctFilter.Distinct || hasGroupBy || aggregates.Count > 0)
                    throw new NotSupportedException("DISTINCT je podržan samo u SELECT-u bez agregata i bez GROUP BY.");
                foreach (var item in selectItems)
                {
                    if (item.Expression is not (Expression.Identifier or Expression.CompoundIdentifier))
                        throw new NotSupportedException($"Uz DISTINCT su podržane samo kolone, dobijeno: {item.Expression.ToSql()}");
                    groupKeys.Add(BuildExpr(item.Expression));
                }
                hasGroupBy = true;
            }

            if (!hasGroupBy && aggregates.Count > 0 && selectItems.Any(i => !ExpressionRewriter.IsAggregate(i.Expression)))
                throw new NotSupportedException(
                    "Agregat bez GROUP BY ne sme se mešati sa neagregatnim stavkama u SELECT listi " +
                    "(SQLite tada vraća proizvoljan red; semantika grain-a nije definisana).");

            if (hasGroupBy)
                EnsureSelectedColumnsAreGrouped(selectItems, groupKeys);

            if (hasGroupBy || aggregates.Count > 0)
            {
                plan = new AggregateNode
                {
                    Input = plan,
                    GroupKeys = groupKeys,
                    Aggregates = aggregates
                };
            }

            // 5. Projektovanje izlaznih kolona na kraju plana
            plan = BuildProjection(plan, selectItems, aggregates);

            return plan;
        }

        /// FROM, JOIN i WHERE deo. Odvojeno od Build, jer BlockShaper-u treba pre nego što su sređeni SELECT i GROUP BY.
        public RelNode BuildInput(SqlParser.Ast.Select sqlSelect)
        {
            if (sqlSelect.From is not { Count: 1 })
            {
                throw new NotSupportedException($"Očekivana tačno jedna FROM stavka, dobijeno: {sqlSelect.From?.Count ?? 0}");
            }

            var fromItem = sqlSelect.From[0];

            if (fromItem.Relation is not TableFactor.Table table)
                throw new NotSupportedException($"FROM mora biti prosta tabela, dobijeno: {fromItem.Relation?.GetType().Name}");

            // 1. Bazni ScanNode (primarna tabela iz FROM)
            RelNode plan = BuildScan(table);

            // 2. JOIN obrada
            if (fromItem.Joins is not null)
            {
                foreach (var join in fromItem.Joins)
                {
                    plan = BuildJoin(plan, join);
                }
            }

            // 3. WHERE obrada (Selection)
            if (sqlSelect.Selection is not null)
            {
                plan = new FilterNode
                {
                    Input = plan,
                    Predicate = BuildPredicate(sqlSelect.Selection)
                };
            }

            return plan;
        }

        private static void RejectUnsupportedClauses(params (string Clause, object? Value)[] clauses)
        {
            foreach (var (clause, value) in clauses)
            {
                if (IsPresent(value))
                    throw new NotSupportedException(
                        $"Klauza {clause} je van podržanog §3.1 fragmenta (V1 je ne analizira, pa bi je tiho izgubio).");
            }
        }

        // Polja mogu biti klasa (null = nema), kolekcija (prazna = nema) ili bool/enum.
        // Ako neki upit bez klauze X ipak baci "X nije podržan", to polje ima podrazumevanu
        // vrednost koja nije null - prilagodi ovde ili ukloni polje iz liste.
        private static bool IsPresent(object? value) => value switch
        {
            null => false,
            bool flag => flag,
            Enum e => Convert.ToInt64(e) != 0,
            ICollection collection => collection.Count > 0,
            _ => true
        };

        private static List<Expr> BuildGroupKeys(GroupByExpression? groupBy, out bool hasGroupBy)
        {
            switch (groupBy)
            {
                case null:
                    hasGroupBy = false;
                    return [];

                case GroupByExpression.Expressions { ColumnNames.Count: > 0 } expressions:
                    hasGroupBy = true;
                    var keys = new List<Expr>();
                    foreach (var expression in expressions.ColumnNames)
                    {
                        // SQLite "GROUP BY 1" znači "po prvoj koloni SELECT liste", a ne "po konstanti 1".
                        if (expression is not (Expression.Identifier or Expression.CompoundIdentifier))
                            throw new NotSupportedException(
                                $"GROUP BY ključ mora biti kolona, dobijeno: {expression.ToSql()}");
                        keys.Add(BuildExpr(expression));
                    }
                    return keys;

                case GroupByExpression.Expressions:
                    // prazna lista = nema GROUP BY (parser može ovako da predstavi odsustvo)
                    hasGroupBy = false;
                    return [];

                default:
                    // npr. GROUP BY ALL - ranije se tiho ignorisalo
                    throw new NotSupportedException(
                        $"Oblik GROUP BY-a '{groupBy.GetType().Name}' nije podržan (samo lista izraza).");
            }
        }

        private static ScanNode BuildScan(TableFactor.Table table) => new()
        {
            TableName = SqlIdentifier.FromObjectName(table.Name.ToString()),
            Alias = table.Alias?.Name.Value   // .Value je ime bez navodnika (ToString() ih može vratiti)
        };

        private static JoinNode BuildJoin(RelNode left, Join join)
        {
            if (join.Relation is not TableFactor.Table table)
                throw new NotSupportedException($"JOIN mora biti nad prostom tabelom, dobijeno: {join.Relation?.GetType().Name}");

            RelNode right = BuildScan(table);

            var (kind, constraint) = join.JoinOperator switch
            {
                JoinOperator.Inner inner => (JoinKind.Inner, inner.JoinConstraint),
                JoinOperator.LeftOuter leftOuter => (JoinKind.Left, leftOuter.JoinConstraint),
                _ => throw new NotSupportedException(
                    $"Podržani su INNER i LEFT JOIN, dobijeno: {join.JoinOperator?.GetType().Name}")
            };

            if (constraint is not JoinConstraint.On onConstraint)
                throw new NotSupportedException($"Podržan je samo ON uslov, dobijeno: {constraint.GetType().Name}");

            return new JoinNode
            {
                Left = left,
                Right = right,
                Kind = kind,
                On = BuildPredicate(onConstraint.Expression)
            };
        }

        private static Expr BuildPredicate(Expression expression)
        {
            switch (expression)
            {
                case Expression.Nested nested:
                    return BuildPredicate(nested.Expression);
                case Expression.BinaryOp { Op: BinaryOperator.And } and:
                    return new Conjunction { Items = [BuildPredicate(and.Left), BuildPredicate(and.Right)] };
                case Expression.BinaryOp { Op: BinaryOperator.Eq, Left: var l, Right: var r } when IsSimple(l) && IsSimple(r):
                    return new Comparison { Left = BuildExpr(l), Op = "=", Right = BuildExpr(r) };
                default:
                    // Podupit može imati svoj agregat koji ne proveravamo, pa ne sme tiho da prođe. Provera je
                    // namerno gruba: i tekst 'select' u stringu odbija upit, ali to je glasno i bezopasno.
                    var sql = expression.ToSql();
                    if (Regex.IsMatch(sql, @"\bSELECT\b", RegexOptions.IgnoreCase))
                        throw new NotSupportedException($"Podupit u WHERE/ON uslovu nije podržan: {sql}");
                    return new OpaquePredicate { Sql = sql, Columns = CollectColumns(expression) };
            }
        }

        /// Sve kolone koje se pominju u izrazu, na bilo kojoj dubini (npr. u "o.v LIKE 'a' OR c.id > 3").
        private static List<ColumnRef> CollectColumns(Expression expression) =>
            ExpressionRewriter.AllOf(expression)
                .Where(e => e is Expression.Identifier or Expression.CompoundIdentifier)
                .Select(e => (ColumnRef)BuildExpr(e))
                .ToList();

        private static bool IsSimple(Expression e) =>
            e is Expression.Identifier or Expression.CompoundIdentifier
              or Expression.LiteralValue { Value: Value.Number or Value.SingleQuotedString };

        private static Expr BuildExpr(Expression expression)
        {
            return expression switch
            {
                Expression.CompoundIdentifier compound => new ColumnRef
                {
                    Table = compound.Idents.Count > 1 ? compound.Idents[0].Value : null,
                    Column = compound.Idents[^1].Value
                },
                Expression.Identifier identifier => new ColumnRef
                {
                    Table = null,
                    Column = identifier.Ident.Value
                },
                // Problem 13: InvariantCulture. Bez toga se "3.14" na računaru sa decimalnim
                // zarezom čita kao 314 (tačka = separator hiljada). NumberStyles.Float namerno
                // isključuje separator hiljada.
                Expression.LiteralValue { Value: SqlParser.Ast.Value.Number number } =>
                    new Literal
                    {
                        Value = double.Parse(number.Value, NumberStyles.Float, CultureInfo.InvariantCulture),
                        Sql = number.Value
                    },
                Expression.LiteralValue { Value: Value.SingleQuotedString text } =>
                    new Literal { Value = text.Value, Sql = "'" + text.Value.Replace("'", "''") + "'" },
                Expression.BinaryOp binaryOp => new Comparison
                {
                    Left = BuildExpr(binaryOp.Left),
                    Op = BuildBinaryOperator(binaryOp.Op),
                    Right = BuildExpr(binaryOp.Right)
                },
                _ => throw new NotSupportedException($"Nepodržan tip izraza: {expression.GetType().Name}")
            };
        }

        // Problem 14 (namerno NEPROMENJENO): samo "=". Svaki novi operator (<, >, AND, IN...) mora
        // da stigne zajedno sa proverom Op == "=" u GrainAnalyzer.ResolveJoinColumns - vidi napomenu.
        private static string BuildBinaryOperator(BinaryOperator op) => op switch
        {
            BinaryOperator.Eq => "=",
            _ => throw new NotSupportedException(
                $"Nepodržan operator poređenja: {op} - proveri tačan naziv u BinaryOperator enum-u pre dodavanja")
        };

        private static AggregateExpr BuildAggregate(Expression.Function function)
        {
            var name = function.Name.ToString().ToUpperInvariant();

            // SUM(x) OVER (...) je window funkcija (ne skuplja redove), a FILTER (WHERE ...) menja
            // šta se sabira - ni jedno ne sme tiho da prođe.
            if (IsPresent(function.Over))
                throw new NotSupportedException("Window funkcije (OVER) nisu podržane.");
            if (IsPresent(function.Filter))
                throw new NotSupportedException("FILTER (WHERE ...) uz agregat nije podržan.");

            if (function.Args is not FunctionArguments.List { ArgumentList: var argList } || argList.Args is null)
                throw new NotSupportedException($"Funkcija {name} nije podržan agregat.");

            var distinct = argList.DuplicateTreatment == DuplicateTreatment.Distinct;

            // COUNT(*): argument je "džoker", ne izraz.
            if (argList.Args is [FunctionArg.Unnamed { FunctionArgExpression: FunctionArgExpression.Wildcard }])
            {
                if (name != "COUNT" || distinct)
                    throw new NotSupportedException($"{name}(*) nije podržan; podržan je samo COUNT(*).");
                return new AggregateExpr { Kind = AggregateKind.CountStar };
            }

            if (argList.Args is not [FunctionArg.Unnamed { FunctionArgExpression: FunctionArgExpression.FunctionExpression argument }])
                throw new NotSupportedException($"{name} očekuje tačno jedan argument.");


            AggregateKind kind;
            switch (name)
            {
                case "SUM": kind = AggregateKind.Sum; break;
                case "COUNT": kind = distinct ? AggregateKind.CountDistinct : AggregateKind.CountExpr; break;
                case "AVG": kind = distinct ? AggregateKind.AvgDistinct : AggregateKind.Avg; break;
                case "MIN": kind = AggregateKind.Min; break;
                case "MAX": kind = AggregateKind.Max; break;
                default: throw new NotSupportedException($"Funkcija {name} nije podržan agregat.");
            }

            return new AggregateExpr { Kind = kind, Argument = BuildMeasure(argument.Expression), Distinct = distinct };
        }

        /// Argument agregata ili stavka SELECT liste: kolona, broj, +, -, *, / nad njima (stretch S1), a sve drugo
        /// kao tekst sa spiskom kolona (OpaqueExpr).
        private static Expr BuildMeasure(Expression expression)
        {
            switch (expression)
            {
                case Expression.Nested nested:
                    return BuildMeasure(nested.Expression);
                case Expression.Identifier or Expression.CompoundIdentifier
                     or Expression.LiteralValue { Value: Value.Number or Value.SingleQuotedString }:
                    return BuildExpr(expression);
                case Expression.BinaryOp { Op: BinaryOperator.Plus or BinaryOperator.Minus
                                              or BinaryOperator.Multiply or BinaryOperator.Divide } binary:
                    var op = binary.Op switch
                    {
                        BinaryOperator.Plus => "+",
                        BinaryOperator.Minus => "-",
                        BinaryOperator.Multiply => "*",
                        _ => "/"
                    };
                    return new Arithmetic { Left = BuildMeasure(binary.Left), Op = op, Right = BuildMeasure(binary.Right) };
                default:
                    var sql = expression.ToSql();
                    if (ExpressionRewriter.HasAggregate(expression))
                        throw new NotSupportedException($"Agregat unutar izraza nije podržan na ovom mestu: {sql}");
                    // Podupit krije svoj spoj, random() daje drugu vrednost svaki put, a kolacija menja šta znači "isto".
                    if (Regex.IsMatch(sql, @"\b(SELECT|RANDOM|RANDOMBLOB|COLLATE|OVER)\b", RegexOptions.IgnoreCase))
                        throw new NotSupportedException($"Izraz nije podržan: {sql}");
                    return new OpaqueExpr { Sql = sql, Columns = CollectColumns(expression) };
            }
        }

        /// U SQLite-u je "SELECT o.id, SUM(...) GROUP BY c.id" dozvoljeno, ali o.id je tada vrednost
        /// iz proizvoljnog reda grupe. Takav rezultat nema sa čim da se uporedi, pa ga odbijamo.
        private static void EnsureSelectedColumnsAreGrouped(
            List<(Expression Expression, string? Alias)> selectItems, List<Expr> groupKeys)
        {
            foreach (var item in selectItems)
            {
                if (ExpressionRewriter.IsAggregate(item.Expression)) continue;

                if (BuildExpr(item.Expression) is not ColumnRef column)
                    throw new NotSupportedException(
                        $"Uz GROUP BY, SELECT lista sme da sadrži samo kolone iz GROUP BY i agregate: {item.Expression.ToSql()}");

                var grouped = groupKeys.OfType<ColumnRef>().Any(key => SameColumn(key, column));
                if (!grouped)
                    throw new NotSupportedException(
                        $"Kolona {item.Expression.ToSql()} je u SELECT listi, a nije u GROUP BY " +
                        "(SQLite bi uzeo vrednost iz proizvoljnog reda grupe).");
            }
        }

        // Isto ime kolone, i ista tabela ako su obe napisane sa prefiksom.
        private static bool SameColumn(ColumnRef a, ColumnRef b)
        {
            if (!string.Equals(a.Column, b.Column, StringComparison.OrdinalIgnoreCase)) return false;
            if (a.Table is null || b.Table is null) return true;
            return string.Equals(a.Table, b.Table, StringComparison.OrdinalIgnoreCase);
        }
    }
}
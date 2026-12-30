using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using SqlParser;
using SqlParser.Ast;

namespace GrainCompiler.Core.Semantics
{
    /// <summary>
    /// Svodi blok na oblik koji RelNodeBuilder razume: SELECT samo sa kolonama iz GROUP BY i golim agregatima.
    /// Sve preko toga ide u još jedan, spoljni blok koji čita rezultat prvog:
    ///
    ///   SELECT c.name, SUM(o.amount) * 1.0 / COUNT(o.id) AS prosek ... GROUP BY c.id
    ///   HAVING COUNT(o.id) > 3 ORDER BY SUM(o.amount) DESC LIMIT 5
    ///
    ///   →  glavni_upit_grupe:  SELECT c.name AS k0, SUM(o.amount) AS a0, COUNT(o.id) AS a1 ... GROUP BY c.id, c.name
    ///      glavni_upit:        SELECT k0 AS name, a0 * 1.0 / a1 AS prosek FROM glavni_upit_grupe WHERE a1 > 3
    ///      (prikaz)            ORDER BY a0 DESC LIMIT 5
    ///
    /// Fan-out se dešava samo u prvom bloku. Spoljni ima jednu tabelu i nijedan agregat, pa u njemu nema šta
    /// da se proverava, a pravila i popravke za prvi blok ostaju potpuno isti kao do sada.
    /// </summary>
    public sealed class BlockShaper
    {
        private readonly QueryBlock _block;
        private readonly Query _query;
        private readonly SqlParser.Ast.Select _select;
        private readonly QueryFacts _facts;
        private readonly List<(Expression Expression, string? Alias)> _items;

        // Sadržaj prvog (grupisanog) bloka: šta se računa i pod kojim imenom ga spoljni blok čita.
        private readonly List<(Expression Expression, string Name)> _inner = [];
        private readonly List<ColumnRef> _keys = [];
        private readonly HashSet<string> _writtenKeys = new(StringComparer.OrdinalIgnoreCase);
        private RowDetermination _group = null!;

        public static IReadOnlyList<QueryBlock> Shape(QueryBlock block, SchemaCatalog catalog) =>
            new BlockShaper(block, catalog).Run();

        private BlockShaper(QueryBlock block, SchemaCatalog catalog)
        {
            _block = block;
            _query = block.Statement.Query;
            _select = ((SetExpression.SelectExpression)_query.Body).Select;
            _facts = QueryFacts.From(new RelNodeBuilder().BuildInput(_select), catalog);
            _items = RelNodeBuilder.UnwrapProjection(ExpandStar());
        }

        private IReadOnlyList<QueryBlock> Run()
        {
            if (!_block.IsMain && (_query.Limit is not null || _query.Offset is not null))
                throw new NotSupportedException($"{_block.Label}: LIMIT je podržan samo u glavnom upitu.");
            // Redosled redova u međurezultatu ne znači ništa, pa se ORDER BY u WITH delu slobodno izostavlja.
            var order = _block.IsMain ? _query.OrderBy?.Expressions?.ToList() ?? [] : [];

            var isGrouped = _select.GroupBy is GroupByExpression.Expressions { ColumnNames.Count: > 0 }
                            || _select.Having is not null
                            || _items.Any(i => ExpressionRewriter.HasAggregate(i.Expression))
                            || order.Any(o => ExpressionRewriter.HasAggregate(o.Expression));

            return isGrouped ? ShapeGrouped(order) : [ShapePlain(order)];
        }

        // ---------------------------------------------------------------- blok bez grupa

        private QueryBlock ShapePlain(List<OrderByExpression> order)
        {
            var items = _items.ToList();
            var terms = new List<string>();
            foreach (var term in order)
            {
                var position = VisibleItem(term.Expression);
                if (position < 0)
                {
                    if (_select.Distinct is not null)
                        throw new NotSupportedException("Uz DISTINCT, ORDER BY može samo po kolonama iz SELECT liste.");
                    items.Add((term.Expression, $"gc_sort{terms.Count}"));
                }
                terms.Add(Term(position < 0 ? term.Expression.ToSql() : $"{position + 1}", term));
            }
            return Rebuild(_block, _select with { Projection = Projection(items) }, terms, items.Count - _items.Count);
        }

        // ---------------------------------------------------------------- blok sa grupama

        private IReadOnlyList<QueryBlock> ShapeGrouped(List<OrderByExpression> order)
        {
            if (_select.Distinct is not null)
                throw new NotSupportedException("DISTINCT zajedno sa GROUP BY ili agregatom nije podržan.");

            var written = (_select.GroupBy as GroupByExpression.Expressions)?.ColumnNames?.ToList() ?? [];
            foreach (var expression in written)
            {
                var column = ToColumn(ResolveGroupKey(expression))
                             ?? throw new NotSupportedException($"GROUP BY ključ mora biti kolona, dobijeno: {expression.ToSql()}");
                if (!_writtenKeys.Add(Id(column))) continue;
                _keys.Add(column);
            }
            // Kolone koje su u celoj grupi iste (S9): isto pitanje kao za ključeve bloka, "šta je poznato ako znam ključ grupe".
            _group = new RowDetermination(_facts, [], _keys.ToList());

            var positions = order.Select(o => VisibleItem(o.Expression)).ToList();
            var isSimple = _select.Having is null && positions.All(p => p >= 0)
                           && _items.All(i => ExpressionRewriter.IsAggregate(i.Expression) || ToColumn(i.Expression) is not null);

            if (isSimple)
            {
                foreach (var item in _items)
                    if (ToColumn(item.Expression) is { } column) RequireInGroup(column);
                var simpleTerms = order.Select((o, i) => Term($"{positions[i] + 1}", o)).ToList();
                // GROUP BY se prepisuje samo ako mora (dodata kolona, redni broj ili AS ime). Inače ostaje kako je napisan.
                var asWritten = _keys.Count == written.Count && written.All(w => ToColumn(w) is not null);
                return [Rebuild(_block, asWritten ? _select : _select with { GroupBy = GroupBy() }, simpleTerms, hidden: 0)];
            }

            // Dva bloka. Replace usput puni _inner: svaki agregat i svaka kolona dobijaju mesto u prvom bloku.
            var outer = _items.Select(i => (Expression: Replace(i.Expression), Alias: i.Alias ?? ToColumn(i.Expression)?.Column)).ToList();
            var having = _select.Having is null ? null : Replace(_select.Having);
            var terms = new List<string>();
            for (var i = 0; i < order.Count; i++)
            {
                if (positions[i] >= 0) { terms.Add(Term($"{positions[i] + 1}", order[i])); continue; }
                var expression = Replace(order[i].Expression);
                outer.Add((expression, $"gc_sort{i}"));
                terms.Add(Term(expression.ToSql(), order[i]));
            }
            // SELECT 1 ... GROUP BY x: prvi blok mora da vrati bar jednu kolonu.
            if (_inner.Count == 0) _inner.Add((Number("1"), "k0"));

            var innerName = _block.Name + "_grupe";
            var innerSelect = _select with
            {
                Projection = Projection(_inner.Select(i => (i.Expression, (string?)i.Name))),
                GroupBy = GroupBy(),
                Having = null
            };
            var inner = Rebuild(_block with { Name = innerName, IsMain = false, ColumnNames = null }, innerSelect, [], hidden: 0);

            var template = ((SetExpression.SelectExpression)((Statement.Select)new SqlFrontend()
                .Parse($"SELECT 1 FROM \"{innerName}\"")).Query.Body).Select;
            var outerSelect = template with { Projection = Projection(outer), Selection = having };
            return [inner, Rebuild(_block with { Label = _block.Label + ", završni deo" }, outerSelect, terms, outer.Count - _items.Count)];
        }

        /// Izraz za spoljni blok: agregati i kolone zamenjeni imenima iz prvog bloka.
        private Expression Replace(Expression expression) => ExpressionRewriter.Rewrite(expression, e =>
        {
            if (ExpressionRewriter.IsAggregate(e))
                return NameInInner(e, "a");

            if (e is not (Expression.Identifier or Expression.CompoundIdentifier))
                return null;   // nije ni jedno ni drugo: siđi dublje

            if (ToColumn(e) is { } column)
            {
                RequireInGroup(column);
                return NameInInner(e, "k", Id(column));
            }
            // HAVING i ORDER BY smeju da pominju i AS ime iz SELECT liste. Prava kolona ima prednost, kao u SQLite-u.
            if (e is Expression.Identifier name && ItemNamed(name.Ident.Value) is { } item)
                return new Expression.Nested(Replace(item));
            throw new NotSupportedException($"Kolona '{e.ToSql()}' ne postoji ili je dvosmislena.");
        });

        private readonly Dictionary<string, string> _names = [];   // šta se računa → ime u prvom bloku

        private Expression NameInInner(Expression expression, string prefix, string? id = null)
        {
            id ??= expression.ToSql();
            if (!_names.TryGetValue(id, out var name))
            {
                name = prefix + _names.Values.Count(n => n.StartsWith(prefix));
                _names[id] = name;
                _inner.Add((expression, name));
            }
            return new Expression.Identifier(new Ident(name));
        }

        /// Kolona sme u SELECT ako je u GROUP BY, ili ako je ključ grupe određuje. Tada se dodaje u GROUP BY:
        /// grupe ostaju iste, jer je vrednost u celoj grupi ista.
        private void RequireInGroup(ColumnRef column)
        {
            if (_keys.Any(k => Id(k) == Id(column))) return;
            var name = $"{column.Table}.{column.Column}";
            if (_keys.Count == 0)
                throw new NotSupportedException($"Kolona {name} stoji uz agregat, a upit nema GROUP BY (SQLite bi uzeo vrednost iz proizvoljnog reda).");
            if (!_group.IsKnown(column) || _group.Steps.Any(s => !s.Key.Proven))
                throw new NotSupportedException($"Kolona {name} nije u GROUP BY, a ključ grupe je ne određuje (SQLite bi uzeo vrednost iz proizvoljnog reda grupe).");
            _keys.Add(column);
        }

        // ---------------------------------------------------------------- imena i pozicije

        /// GROUP BY 2 → druga stavka SELECT liste; GROUP BY ime → kolona, a ako takve nema, stavka sa tim AS imenom.
        private Expression ResolveGroupKey(Expression expression)
        {
            if (Position(expression) is { } position) return _items[position].Expression;
            if (expression is Expression.Identifier name && ToColumn(expression) is null && ItemNamed(name.Ident.Value) is { } item) return item;
            return expression;
        }

        /// Redni broj stavke SELECT liste po kojoj se sortira, ili -1. AS ime ima prednost nad kolonom, kao u SQLite-u.
        private int VisibleItem(Expression expression)
        {
            if (Position(expression) is { } position) return position;
            if (expression is Expression.Identifier name)
            {
                var byAlias = _items.FindIndex(i => string.Equals(i.Alias, name.Ident.Value, StringComparison.OrdinalIgnoreCase));
                if (byAlias >= 0) return byAlias;
            }
            return _items.FindIndex(i => i.Expression.ToSql() == expression.ToSql());
        }

        private int? Position(Expression expression)
        {
            if (expression is not Expression.LiteralValue { Value: Value.Number number }) return null;
            if (int.TryParse(number.Value, out var n) && n >= 1 && n <= _items.Count) return n - 1;
            throw new NotSupportedException($"Redni broj {number.Value} ne odgovara nijednoj stavki SELECT liste.");
        }

        private Expression? ItemNamed(string alias) =>
            _items.FirstOrDefault(i => string.Equals(i.Alias, alias, StringComparison.OrdinalIgnoreCase)).Expression;

        private ColumnRef? ToColumn(Expression expression) => expression switch
        {
            Expression.Identifier i => _facts.Resolve(new ColumnRef { Column = i.Ident.Value }),
            Expression.CompoundIdentifier { Idents.Count: 2 } c => _facts.Resolve(new ColumnRef { Table = c.Idents[0].Value, Column = c.Idents[1].Value }),
            _ => null
        };

        private static string Id(ColumnRef c) => $"{c.Table}.{c.Column}".ToLowerInvariant();

        /// SELECT * i t.* → sve kolone redom, da kasniji koraci ne moraju da znaju za zvezdicu.
        private Sequence<SelectItem> ExpandStar()
        {
            var result = new Sequence<SelectItem>();
            foreach (var item in _select.Projection)
            {
                var aliases = item switch
                {
                    SelectItem.Wildcard => _facts.JoinOrder,
                    SelectItem.QualifiedWildcard q => _facts.JoinOrder
                        .Where(a => string.Equals(a, SqlIdentifier.FromObjectName(q.Name.ToString()), StringComparison.OrdinalIgnoreCase)).ToList(),
                    _ => null
                };
                if (aliases is null) { result.Add(item); continue; }
                foreach (var alias in aliases)
                    foreach (var column in _facts.Tables[alias].Columns)
                        result.Add(new SelectItem.UnnamedExpression(Column(alias, column.Name)));
            }
            return result;
        }

        // ---------------------------------------------------------------- sklapanje AST-a

        private QueryBlock Rebuild(QueryBlock block, SqlParser.Ast.Select select, List<string> terms, int hidden)
        {
            var query = _query with { Body = new SetExpression.SelectExpression(select), OrderBy = null, Limit = null, Offset = null };
            var result = block with { Statement = new Statement.Select(query) };
            if (!block.IsMain) return result;

            var suffix = new List<string>();
            if (terms.Count > 0) suffix.Add("ORDER BY " + string.Join(", ", terms));
            if (_query.Limit is not null) suffix.Add("LIMIT " + WholeNumber(_query.Limit));
            if (_query.Offset is not null) suffix.Add("OFFSET " + WholeNumber(_query.Offset.Value));
            return result with
            {
                Presentation = suffix.Count == 0 ? null
                    : new Presentation(string.Join("\n", suffix), hidden, CutsRows: _query.Limit is not null)
            };
        }

        private static string WholeNumber(Expression expression) =>
            expression is Expression.LiteralValue { Value: Value.Number number } && long.TryParse(number.Value, out _)
                ? number.Value
                : throw new NotSupportedException($"LIMIT i OFFSET moraju biti celi brojevi, dobijeno: {expression.ToSql()}");

        private static string Term(string expression, OrderByExpression term) =>
            expression + (term.Asc == false ? " DESC" : "")
                       + (term.NullsFirst switch { true => " NULLS FIRST", false => " NULLS LAST", null => "" });

        private GroupByExpression? GroupBy() => _keys.Count == 0 ? null
            : new GroupByExpression.Expressions(new Sequence<Expression>(_keys.Select(k => Column(k.Table!, k.Column))));

        private static Sequence<SelectItem> Projection(IEnumerable<(Expression Expression, string? Alias)> items) =>
            new(items.Select(i => i.Alias is null
                ? (SelectItem)new SelectItem.UnnamedExpression(i.Expression)
                : new SelectItem.ExpressionWithAlias(i.Expression, new Ident(i.Alias, '"'))));

        private static Expression Column(string table, string column) =>
            new Expression.CompoundIdentifier([new Ident(table, '"'), new Ident(column, '"')]);

        private static Expression Number(string text) => new Expression.LiteralValue(new Value.Number(text));
    }
}

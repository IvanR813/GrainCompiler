using System.Globalization;
using System.Text.RegularExpressions;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Semantics;

namespace GrainCompiler.Core.Verify
{
    /// <summary>
    /// Pravi podatke KROJENE PO UPITU, da bi se spojevi pogodili, a uslovi prošli.
    ///
    /// Potpuno nasumična baza retko pogodi upit sa četiri tabele i uslovom "status = 'placeno'": spoj je prazan,
    /// pa se greška ne vidi. Zato se ovde ne prave redovi pojedinačnih tabela, nego odjednom ceo RED SPOJA:
    ///
    ///   o.customer_id = c.id  i  p.customer_id = c.id   →  sve tri kolone dobijaju ISTU vrednost
    ///   p.id = 7                                        →  p.id dobija 7
    ///   o.amount > 100                                  →  brojevi 99, 100 i 101 su među mogućim vrednostima
    ///
    /// Sledeći red spoja deo vrednosti prepiše od prethodnog. Tako nastaju baš redovi kakvi prave fan-out:
    /// isti kupac i ista porudžbina, a druga uplata.
    ///
    /// Kolone koje moraju biti jednake čine jednu "klasu". Klase se spajaju algoritmom union-find.
    /// </summary>
    public sealed class QueryShape
    {
        private sealed record Slot(TableInfo Table, string Id);   // jedno pojavljivanje prave tabele u upitu

        private readonly List<Slot> _slots = [];
        private readonly Dictionary<string, string> _parent = new(StringComparer.OrdinalIgnoreCase);   // union-find
        private readonly Dictionary<string, object> _constants = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _numeric = new(StringComparer.OrdinalIgnoreCase);   // klase sa bar jednom brojčanom kolonom
        private readonly List<object> _numbers = [1L, 2L, 3L];
        private readonly List<object> _texts = ["a", "b", "c"];

        public QueryShape(IReadOnlyList<AnalyzedBlock> blocks, string sql)
        {
            // Rezultat ranijeg bloka → odakle je svaka njegova kolona (null za agregate, njih ne možemo da zadamo).
            var outputs = new Dictionary<string, Dictionary<string, string?>>(StringComparer.OrdinalIgnoreCase);
            foreach (var block in blocks) AddBlock(block, outputs);

            // Tekstualna i brojčana kolona u istoj klasi: samo broj može da stane u obe (1 se u tekstu čuva kao '1').
            foreach (var slot in _slots)
                foreach (var column in slot.Table.Columns.Where(c => c.ComparisonGroup != ComparisonGroup.Text))
                    _numeric.Add(Find($"{slot.Id}.{column.Name}"));

            foreach (Match m in Regex.Matches(sql, @"'((?:[^']|'')*)'|(?<![\w.])(\d+(?:\.\d+)?)"))
            {
                if (m.Groups[1].Success)
                {
                    var text = m.Groups[1].Value.Replace("''", "'").Replace("%", "");
                    _texts.AddRange([text, text + "1"]);   // vrednost iz upita i nešto odmah posle nje
                }
                else AddNumber(double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            }
        }

        private void AddNumber(double n)
        {
            foreach (var x in new[] { n - 1, n, n + 1 })
                _numbers.Add(x == Math.Floor(x) && Math.Abs(x) < 1e15 ? (long)x : x);
        }

        // ---------------------------------------------------------------- čitanje upita

        private void AddBlock(AnalyzedBlock block, Dictionary<string, Dictionary<string, string?>> outputs)
        {
            var parts = PlanParts.Of(block.Plan);
            var facts = QueryFacts.From(parts.Input, block.Catalog);

            // Čvor kolone: za pravu tabelu "blok/alias.kolona", za rezultat ranijeg bloka čvor kolone iz koje potiče.
            string? Node(ColumnRef column)
            {
                if (facts.Resolve(column) is not { } c) return null;
                var table = facts.Tables[c.Table!];
                return outputs.TryGetValue(table.Name, out var origin) ? origin.GetValueOrDefault(c.Column) : $"{block.Name}/{c.Table}.{c.Column}";
            }

            foreach (var (alias, table) in facts.Tables)
                if (!table.IsDerived) _slots.Add(new Slot(table, $"{block.Name}/{alias}"));

            VisitConditions(parts.Input, condition =>
            {
                switch (condition)
                {
                    case Comparison { Op: "=", Left: ColumnRef l, Right: ColumnRef r } when Node(l) is { } a && Node(r) is { } b:
                        Union(a, b);
                        break;
                    case Comparison { Op: "=", Left: ColumnRef c, Right: Literal value } when Node(c) is { } node:
                        _constants[Find(node)] = Plain(value);
                        break;
                    case Comparison { Op: "=", Left: Literal value, Right: ColumnRef c } when Node(c) is { } node:
                        _constants[Find(node)] = Plain(value);
                        break;
                }
            });

            if (block.Output is null) return;
            outputs[block.Name] = parts.Project.Items.ToDictionary(
                i => i.Alias!, i => i is ExprOutput { Expr: ColumnRef c } ? Node(c) : null, StringComparer.OrdinalIgnoreCase);
        }

        private static void VisitConditions(RelNode node, Action<Expr> visit)
        {
            switch (node)
            {
                case FilterNode f: VisitConditions(f.Input, visit); Split(f.Predicate); break;
                case JoinNode j: VisitConditions(j.Left, visit); Split(j.On); break;
            }

            void Split(Expr e)
            {
                if (e is Conjunction and) foreach (var item in and.Items) Split(item);
                else visit(e);
            }
        }

        private static object Plain(Literal literal) =>
            literal.Value is double d && d == Math.Floor(d) && Math.Abs(d) < 1e15 ? (long)d : literal.Value;

        // ---------------------------------------------------------------- union-find

        /// Predstavnik klase: ide se od roditelja do roditelja dok se ne stigne do čvora koji je sam sebi roditelj.
        private string Find(string node)
        {
            while (_parent.TryGetValue(node, out var parent) && parent != node) node = parent;
            return node;
        }

        private void Union(string a, string b)
        {
            var (x, y) = (Find(a), Find(b));
            if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase)) return;
            _parent[x] = y;
            if (_constants.Remove(x, out var constant)) _constants.TryAdd(y, constant);
        }

        // ---------------------------------------------------------------- pravljenje podataka

        /// Redovi za jednu bazu: (tabela, vrednosti kolona redom).
        public IEnumerable<(TableInfo Table, object?[] Values)> CreateRows(Random random)
        {
            var previous = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var tuples = random.Next(2, 5);
            var keep = new[] { 0.3, 0.6, 0.85 }[random.Next(3)];   // koliko često se vrednost prepisuje od prethodnog reda

            for (var t = 0; t < tuples; t++)
            {
                var current = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var slot in _slots)
                {
                    var values = new object?[slot.Table.Columns.Count];
                    for (var i = 0; i < values.Length; i++)
                    {
                        var column = slot.Table.Columns[i];
                        var node = $"{slot.Id}.{column.Name}";
                        var id = Find(node);
                        if (!current.TryGetValue(id, out var value))
                        {
                            value = previous.TryGetValue(id, out var old) && random.NextDouble() < keep
                                ? old
                                : NewValue(id, column, isAlone: id == node && !_parent.ContainsValue(id), random);
                            current[id] = value;
                        }
                        values[i] = value ?? (column.IsNullable ? null : 1L);
                    }
                    yield return (slot.Table, values);
                }
                previous = current;
            }
        }

        private object? NewValue(string id, ColumnInfo column, bool isAlone, Random random)
        {
            if (_constants.TryGetValue(id, out var constant)) return constant;
            // NULL samo za kolonu koja nije ni u jednoj jednakosti: NULL u spoju bi red samo izbacio.
            if (isAlone && column.IsNullable && random.Next(6) == 0) return null;
            var pool = _numeric.Contains(id) ? _numbers : _texts;
            return pool[random.Next(pool.Count)];
        }
    }
}

using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;

namespace GrainCompiler.Core.Semantics
{
    /// Sve što detektor treba da zna o FROM/JOIN/WHERE delu upita. Redosled JOIN-ova se namerno ne čuva.
    public sealed class QueryFacts
    {
        public Dictionary<string, TableInfo> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(ColumnRef Left, ColumnRef Right)> Equalities { get; } = [];
        public List<ColumnRef> Constants { get; } = [];
        /// Kolone koje u preživelom redu ne mogu biti NULL jer učestvuju u jednakosti.
        public List<ColumnRef> NotNull { get; } = [];

        public static QueryFacts From(RelNode input, SchemaCatalog catalog)
        {
            var facts = new QueryFacts();
            var predicates = new List<Expr>();
            facts.Visit(input, catalog, predicates);
            // Tek kad su poznate SVE tabele, jer se kolona bez prefiksa traži u svima.
            foreach (var predicate in predicates) facts.AddPredicate(predicate);
            return facts;
        }

        /// Kolona sa prefiksom; ako ga nema, traži se jedina tabela koja ima tu kolonu. Null = ne može se odrediti.
        public ColumnRef? Resolve(ColumnRef column)
        {
            if (column.Table is not null)
                return Tables.TryGetValue(column.Table, out var t) && t.FindColumn(column.Column) is not null ? column : null;

            var owners = Tables.Where(t => t.Value.FindColumn(column.Column) is not null).Select(t => t.Key).ToList();
            return owners.Count == 1 ? new ColumnRef { Table = owners[0], Column = column.Column } : null;
        }

        private void Visit(RelNode node, SchemaCatalog catalog, List<Expr> predicates)
        {
            switch (node)
            {
                case ScanNode scan:
                    if (!catalog.Tables.TryGetValue(scan.TableName, out var table))
                        throw new InvalidOperationException($"Tabela '{scan.TableName}' ne postoji u katalogu. Pogledi nisu podrzani");
                    if (!Tables.TryAdd(scan.Alias ?? scan.TableName, table))
                        throw new NotSupportedException($"Alias '{scan.Alias ?? scan.TableName}' se ponavlja.");
                    break;
                case JoinNode { Kind: JoinKind.Inner } join:
                    Visit(join.Left, catalog, predicates);
                    Visit(join.Right, catalog, predicates);
                    predicates.Add(join.On);
                    break;
                case FilterNode filter:
                    Visit(filter.Input, catalog, predicates);
                    predicates.Add(filter.Predicate);
                    break;
                default:
                    throw new NotSupportedException($"{node.GetType().Name} ispod agregata nije podržan.");
            }
        }

        private ColumnRef Require(ColumnRef column) => Resolve(column) ?? throw new NotSupportedException(
            $"Kolona '{(column.Table is null ? "" : column.Table + ".")}{column.Column}' ne postoji ili je dvosmislena.");

        // Predikat koji ne razumemo se preskače: filter samo uklanja redove, pa nikad ne pravi dupliranje.
        private void AddPredicate(Expr predicate)
        {
            switch (predicate)
            {
                case Conjunction and:
                    foreach (var item in and.Items) AddPredicate(item);
                    break;
                case Comparison { Op: "=", Left: ColumnRef l, Right: ColumnRef r }:
                    var (left, right) = (Require(l), Require(r));
                    NotNull.Add(left);
                    NotNull.Add(right);
                    if (ComparesExactly(left, right)) Equalities.Add((left, right));
                    break;
                case Comparison { Op: "=", Left: ColumnRef c, Right: Literal }:
                    AddConstant(Require(c));
                    break;
                case Comparison { Op: "=", Left: Literal, Right: ColumnRef c }:
                    AddConstant(Require(c));
                    break;
            }
        }
        private void AddConstant(ColumnRef column)
        {
            NotNull.Add(column);
            if (ColumnOf(column).HasBinaryCollation) Constants.Add(column);
        }

        /// Da li jednakost stvarno znači "ista vrednost"? Ne znači ako se tipovi razlikuju ili ako kolacija nije BINARY.
        private bool ComparesExactly(ColumnRef a, ColumnRef b)
        {
            var (x, y) = (ColumnOf(a), ColumnOf(b));
            return x.HasBinaryCollation && y.HasBinaryCollation && x.ComparisonGroup == y.ComparisonGroup && x.ComparisonGroup != ComparisonGroup.Unknown;
        }

        public ColumnInfo ColumnOf(ColumnRef c) => Tables[c.Table!].FindColumn(c.Column)!;
    }

    /// Jedan korak dokaza: "Alias je određen jer su poznate sve kolone ključa Key".
    public sealed record DerivationStep(string Alias, KeyInfo Key);

    /// Pitanje: ako fiksiram JEDAN red mere i JEDNU grupu, koje tabele imaju najviše jedan mogući red?
    /// (groupKeys moraju proći kroz QueryFacts.Resolve.)
    /// Tabela koja ne ispadne određena može da ponovi red mere => fan-out.
    public sealed class RowDetermination
    {
        private readonly QueryFacts _facts;
        private readonly HashSet<(string, string)> _known = [];
        private readonly HashSet<(string, string)> _notNull = [];
        private readonly HashSet<string> _determined = new(StringComparer.OrdinalIgnoreCase);

        public List<DerivationStep> Steps { get; } = [];
        public IEnumerable<string> Undetermined => _facts.Tables.Keys.Where(a => !_determined.Contains(a));

        public RowDetermination(QueryFacts facts, string measureAlias, IEnumerable<ColumnRef> groupKeys)
        {
            _facts = facts;

            // Kolona iz jednakosti ne može biti NULL u redu koji je preživeo JOIN/WHERE.
            foreach (var c in facts.NotNull) _notNull.Add(Id(c));
            foreach (var c in facts.Constants) _known.Add(Id(c));
            foreach (var g in groupKeys)
                if (facts.ColumnOf(g).HasBinaryCollation) _known.Add(Id(g));

            MarkDetermined(measureAlias);

            bool changed;
            do
            {
                changed = false;
                foreach (var (l, r) in facts.Equalities)
                {
                    if (_known.Contains(Id(l))) changed |= _known.Add(Id(r));
                    if (_known.Contains(Id(r))) changed |= _known.Add(Id(l));
                }

                foreach (var (alias, table) in facts.Tables)
                {
                    if (_determined.Contains(alias)) continue;
                    var key = table.Keys.FirstOrDefault(k => k.Columns.All(c => IsFixed(alias, table, c)));
                    if (key is null) continue;
                    Steps.Add(new DerivationStep(alias, key));
                    MarkDetermined(alias);
                    changed = true;
                }
            } while (changed);
        }

        // UNIQUE dozvoljava više NULL-ova, pa nullable kolona važi samo ako je NULL već isključen.
        private bool IsFixed(string alias, TableInfo table, string column) =>
            _known.Contains(Id(alias, column)) &&
            (_notNull.Contains(Id(alias, column)) || !table.FindColumn(column)!.IsNullable);

        private void MarkDetermined(string alias)
        {
            _determined.Add(alias);
            foreach (var c in _facts.Tables[alias].Columns) _known.Add(Id(alias, c.Name));
        }

        private static (string, string) Id(ColumnRef c) => Id(c.Table!, c.Column);   // sve kolone su već razrešene

        private static (string, string) Id(string alias, string column) =>
            (alias.ToLowerInvariant(), column.ToLowerInvariant());
    }
}

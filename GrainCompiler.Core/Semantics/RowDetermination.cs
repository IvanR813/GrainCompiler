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

        /// Jednakosti kod kojih znanje teče samo u jednom smeru: LEFT JOIN, od sačuvane strane ka tabeli koja može
        /// biti dopunjena NULL-ovima (S6), i poređenje teksta sa brojem, od teksta ka broju.
        public List<(ColumnRef From, ColumnRef To)> DirectedEqualities { get; } = [];

        /// LEFT JOIN: kolone desne tabele iz ON jednakosti. Mogu biti NULL samo u "praznom" redu, a takav
        /// red je najviše jedan, pa za određivanje tabele smeju da se koriste i kad su nullable (S6).
        public List<ColumnRef> NullSafe { get; } = [];

        /// Aliasi redom kojim se tabele spajaju.
        public List<string> JoinOrder { get; } = [];

        /// Tabele sa desne strane LEFT JOIN-a koje u rezultatu mogu biti prazne (sve kolone NULL).
        public HashSet<string> MaybeEmpty { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// Da li kolona može biti NULL u redu posle FROM, JOIN i WHERE dela.
        public bool CanBeNull(ColumnRef column)
        {
            if (MaybeEmpty.Contains(column.Table!)) return true;
            var excluded = NotNull.Any(c => Same(c.Table!, column.Table!) && Same(c.Column, column.Column));
            return !excluded && ColumnOf(column).IsNullable;
        }

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private RelNode _input = null!;
        private SchemaCatalog _catalog = null!;

        public static QueryFacts From(RelNode input, SchemaCatalog catalog) => From(input, catalog, []);

        /// <summary>
        /// Iste činjenice, ali pod pretpostavkom da navedene tabele u redu NISU prazne (dopunjene NULL-ovima).
        ///
        /// Koristi se za tabele mere. U "customer c LEFT JOIN orders o" prazan red ima o.amount = NULL, a
        /// SUM, COUNT(kolona) i AVG preskaču NULL. Bitni su samo redovi u kojima je o pravi red, a za njih
        /// ON uslov važi u oba smera, isto kao kod INNER JOIN-a.
        /// </summary>
        public QueryFacts WhenPresent(IEnumerable<string> aliases) => From(_input, _catalog, aliases);

        private static QueryFacts From(RelNode input, SchemaCatalog catalog, IEnumerable<string> presentAliases)
        {
            var present = new HashSet<string>(presentAliases, StringComparer.OrdinalIgnoreCase);

            while (true)
            {
                var facts = new QueryFacts { _input = input, _catalog = catalog };
                var predicates = new List<(Expr Predicate, string? NullableAlias)>();
                facts.Visit(input, catalog, predicates);
                // Tek kad su poznate SVE tabele, jer se kolona bez prefiksa traži u svima.
                foreach (var (predicate, nullableAlias) in predicates)
                {
                    if (nullableAlias is null || present.Contains(nullableAlias)) facts.AddPredicate(predicate);
                    else
                    {
                        facts.MaybeEmpty.Add(nullableAlias);
                        facts.AddLeftJoinPredicate(predicate, nullableAlias);
                    }
                }

                // Kolona koja ne može biti NULL dokazuje da njena tabela nije prazna, pa i njen ON uslov važi
                // u celosti. To može da otkrije još takvih tabela, zato se računa dok se skup ne ustali.
                var before = present.Count;
                foreach (var column in facts.NotNull) present.Add(column.Table!);
                if (present.Count == before) return facts;
            }
        }

        /// Kolona sa prefiksom; ako ga nema, traži se jedina tabela koja ima tu kolonu. Null = ne može se odrediti.
        public ColumnRef? Resolve(ColumnRef column)
        {
            if (column.Table is not null)
                return Tables.TryGetValue(column.Table, out var t) && t.FindColumn(column.Column) is not null ? column : null;

            var owners = Tables.Where(t => t.Value.FindColumn(column.Column) is not null).Select(t => t.Key).ToList();
            return owners.Count == 1 ? new ColumnRef { Table = owners[0], Column = column.Column } : null;
        }

        private void Visit(RelNode node, SchemaCatalog catalog, List<(Expr, string?)> predicates)
        {
            switch (node)
            {
                case ScanNode scan:
                    if (!catalog.Tables.TryGetValue(scan.TableName, out var table))
                        throw new InvalidOperationException($"Tabela '{scan.TableName}' ne postoji u katalogu (pogledi nisu podržani).");
                    if (!Tables.TryAdd(scan.Alias ?? scan.TableName, table))
                        throw new NotSupportedException($"Alias '{scan.Alias ?? scan.TableName}' se ponavlja.");
                    JoinOrder.Add(scan.Alias ?? scan.TableName);
                    break;
                case JoinNode join:
                    Visit(join.Left, catalog, predicates);
                    Visit(join.Right, catalog, predicates);
                    var right = (ScanNode)join.Right;
                    predicates.Add((join.On, join.Kind == JoinKind.Left ? right.Alias ?? right.TableName : null));
                    break;
                case FilterNode filter:
                    Visit(filter.Input, catalog, predicates);
                    predicates.Add((filter.Predicate, null));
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
                    else if (FromTextToNumber(left, right) is { } pair) DirectedEqualities.Add(pair);
                    break;
                case Comparison { Op: "=", Left: ColumnRef c, Right: Literal }:
                    AddConstant(Require(c));
                    break;
                case Comparison { Op: "=", Left: Literal, Right: ColumnRef c }:
                    AddConstant(Require(c));
                    break;
            }
        }
        /// <summary>
        /// ON uslov LEFT JOIN-a ne izbacuje redove leve strane, pa iz njega NE sledi da kolone nisu NULL.
        /// Sledi samo: ako desna tabela ima par, par zadovoljava uslov. Zato:
        ///  - leva = desna kolona: znanje teče samo sleva nadesno;
        ///  - desna = konstanta, desna = desna: važi za desnu tabelu;
        ///  - uslov samo nad levim tabelama: ne kaže ništa, preskače se.
        /// </summary>
        private void AddLeftJoinPredicate(Expr predicate, string nullableAlias)
        {
            bool IsRight(ColumnRef c) => string.Equals(c.Table, nullableAlias, StringComparison.OrdinalIgnoreCase);

            switch (predicate)
            {
                case Conjunction and:
                    foreach (var item in and.Items) AddLeftJoinPredicate(item, nullableAlias);
                    break;

                case Comparison { Op: "=", Left: ColumnRef l, Right: ColumnRef r }:
                    var (left, right) = (Require(l), Require(r));
                    if (!ComparesExactly(left, right))
                    {
                        if (FromTextToNumber(left, right) is { } pair && !IsRight(pair.From) && IsRight(pair.To))
                        {
                            DirectedEqualities.Add(pair);
                            NullSafe.Add(pair.To);
                        }
                        break;
                    }
                    if (IsRight(left) && IsRight(right))
                    {
                        Equalities.Add((left, right));
                        NullSafe.Add(left);
                        NullSafe.Add(right);
                    }
                    else if (IsRight(left) || IsRight(right))
                    {
                        var (from, to) = IsRight(right) ? (left, right) : (right, left);
                        DirectedEqualities.Add((from, to));
                        NullSafe.Add(to);
                    }
                    break;

                case Comparison { Op: "=", Left: ColumnRef c, Right: Literal }:
                    AddLeftJoinConstant(Require(c), IsRight);
                    break;
                case Comparison { Op: "=", Left: Literal, Right: ColumnRef c }:
                    AddLeftJoinConstant(Require(c), IsRight);
                    break;
            }
        }

        private void AddLeftJoinConstant(ColumnRef column, Func<ColumnRef, bool> isRight)
        {
            if (!isRight(column) || !ColumnOf(column).HasBinaryCollation) return;
            Constants.Add(column);
            NullSafe.Add(column);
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
            return x.HasBinaryCollation && y.HasBinaryCollation && x.ComparisonGroup == y.ComparisonGroup
                && x.ComparisonGroup != ComparisonGroup.Unknown;
        }

        /// <summary>
        /// Tekst = broj: SQLite pretvori tekst u broj pa poredi. Zato '01' odgovara samo broju 1 (tekst određuje broj),
        /// ali broj 1 odgovara i tekstu '1' i tekstu '01' (broj ne određuje tekst). Znanje teče samo u jednom smeru.
        /// </summary>
        private (ColumnRef From, ColumnRef To)? FromTextToNumber(ColumnRef a, ColumnRef b)
        {
            var (x, y) = (ColumnOf(a), ColumnOf(b));
            if (!x.HasBinaryCollation || !y.HasBinaryCollation) return null;
            if (y.ComparisonGroup == ComparisonGroup.Number && x.ComparisonGroup != ComparisonGroup.Number) return (a, b);
            if (x.ComparisonGroup == ComparisonGroup.Number && y.ComparisonGroup != ComparisonGroup.Number) return (b, a);
            return null;
        }

        public ColumnInfo ColumnOf(ColumnRef c) => Tables[c.Table!].FindColumn(c.Column)!;
    }

    /// <summary>Jedan korak dokaza: tabela Alias je određena jer su poznate sve kolone ključa Key.</summary>
    /// <param name="Because">Za svaku kolonu ključa: zašto je poznata (npr. "p.id: konstanta u uslovu").</param>
    public sealed record DerivationStep(string Alias, KeyInfo Key, IReadOnlyList<string> Because);

    /// <summary>
    /// Pitanje: ako fiksiram JEDAN red mere i JEDNU grupu, koje tabele imaju najviše jedan mogući red?
    /// Tabela koja ne ispadne određena može da ponovi red mere => fan-out.
    /// (groupKeys moraju proći kroz QueryFacts.Resolve.)
    /// </summary>
    public sealed class RowDetermination
    {
        private readonly QueryFacts _facts;

        // Poznata kolona → zašto je poznata. Ključ je (alias, kolona) malim slovima.
        private readonly Dictionary<(string, string), string> _known = [];
        private readonly HashSet<(string, string)> _notNull = [];
        private readonly HashSet<(string, string)> _nullSafe = [];
        private readonly HashSet<string> _determined = new(StringComparer.OrdinalIgnoreCase);

        /// Tabele iz kojih je mera. Obično jedna; za SUM(i.qty * p.price) dve (S1).
        public IReadOnlyList<string> MeasureAliases { get; }
        public string MeasureAlias => string.Join(", ", MeasureAliases);
        public QueryFacts Facts => _facts;
        public List<DerivationStep> Steps { get; } = [];
        public IEnumerable<string> Undetermined => _facts.Tables.Keys.Where(a => !_determined.Contains(a));

        public RowDetermination(QueryFacts facts, string measureAlias, IEnumerable<ColumnRef> groupKeys)
            : this(facts, [measureAlias], groupKeys)
        {
        }

        public RowDetermination(QueryFacts facts, IReadOnlyList<string> measureAliases, IEnumerable<ColumnRef> groupKeys)
        {
            _facts = facts;
            MeasureAliases = measureAliases;
            foreach (var c in facts.NullSafe) _nullSafe.Add(Id(c));

            // Kolona iz jednakosti ne može biti NULL u redu koji je preživeo JOIN/WHERE.
            foreach (var c in facts.NotNull) _notNull.Add(Id(c));
            foreach (var c in facts.Constants) Learn(Id(c), "konstanta u uslovu");
            foreach (var g in groupKeys)
                if (facts.ColumnOf(g).HasBinaryCollation) Learn(Id(g), "ključ grupe");

            // Red mere je kombinacija po jednog reda iz svake tabele mere.
            foreach (var alias in measureAliases)
                MarkDetermined(alias, "red mere");

            bool changed;
            do
            {
                changed = false;
                foreach (var (l, r) in facts.Equalities)
                {
                    if (_known.ContainsKey(Id(l))) changed |= Learn(Id(r), $"{Show(l)} = {Show(r)}");
                    if (_known.ContainsKey(Id(r))) changed |= Learn(Id(l), $"{Show(l)} = {Show(r)}");
                }
                foreach (var (from, to) in facts.DirectedEqualities)
                {
                    if (_known.ContainsKey(Id(from))) changed |= Learn(Id(to), $"{Show(to)} = {Show(from)} (važi samo u ovom smeru)");
                }

                foreach (var (alias, table) in facts.Tables)
                {
                    if (_determined.Contains(alias)) continue;
                    // Jači dokaz prvo: ako tabelu određuje i PK i ključ viđen samo u podacima, koristi PK.
                    var key = table.Keys.Where(k => k.Usable)
                                        .OrderBy(k => k.Proven ? 0 : 1)
                                        .FirstOrDefault(k => k.Columns.All(c => IsFixed(alias, table, k, c)));
                    if (key is null) continue;

                    var because = key.Columns.Select(c => $"{alias}.{c}: {_known[Id(alias, c)]}").ToList();
                    Steps.Add(new DerivationStep(alias, key, because));
                    MarkDetermined(alias, $"{alias} je određena");
                    changed = true;
                }
            } while (changed);
        }

        /// <summary>
        /// Da li je vrednost kolone zaista ista u svakom redu koji ima isti red mere i istu grupu.
        ///
        /// Za tabelu koja može biti prazna (LEFT JOIN) to važi tek kad su određene sve tabele pre nje:
        /// inače jedan levi red može imati par, a drugi ne, pa je vrednost jednom prava, a jednom NULL.
        /// </summary>
        public bool IsKnown(ColumnRef column)
        {
            if (!_known.ContainsKey(Id(column))) return false;
            if (!_facts.MaybeEmpty.Contains(column.Table!)) return true;
            return _facts.JoinOrder
                .TakeWhile(a => !string.Equals(a, column.Table, StringComparison.OrdinalIgnoreCase))
                .All(_determined.Contains);
        }

        /// Poznate kolone jedne tabele (za objašnjenje zašto tabela NIJE određena).
        public IReadOnlyList<string> KnownColumns(string alias) =>
            _facts.Tables[alias].Columns
                .Where(c => _known.ContainsKey(Id(alias, c.Name)))
                .Select(c => c.Name)
                .ToList();

        // UNIQUE dozvoljava više NULL-ova, pa nullable kolona važi samo ako je NULL već isključen.
        private bool IsFixed(string alias, TableInfo table, KeyInfo key, string column) =>
            _known.ContainsKey(Id(alias, column)) &&
            (key.NullSafe || _notNull.Contains(Id(alias, column)) || _nullSafe.Contains(Id(alias, column))
             || !table.FindColumn(column)!.IsNullable);

        private void MarkDetermined(string alias, string reason)
        {
            _determined.Add(alias);
            foreach (var c in _facts.Tables[alias].Columns) Learn(Id(alias, c.Name), reason);
        }

        /// Upisuje kolonu kao poznatu; vraća true samo ako ranije nije bila poznata.
        /// Zadržava se PRVI razlog, jer je to onaj kojim je kolona zaista postala poznata.
        private bool Learn((string, string) id, string reason) => _known.TryAdd(id, reason);

        private static string Show(ColumnRef c) => $"{c.Table}.{c.Column}";

        private static (string, string) Id(ColumnRef c) => Id(c.Table!, c.Column);   // sve kolone su već razrešene

        private static (string, string) Id(string alias, string column) =>
            (alias.ToLowerInvariant(), column.ToLowerInvariant());
    }
}

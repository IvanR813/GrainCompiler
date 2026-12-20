using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Ir;
using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    public sealed class GrainAnalyzer
    {
        private readonly SchemaCatalog _catalog;
        private readonly ISchemaCardinalityInferer _inferer;
        private readonly Dictionary<string, GrainUnit> _unitsByAlias = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<RelNode, GrainDescriptor> _grainByNode = new();

        public GrainAnalyzer(SchemaCatalog catalog)
            : this(catalog, new ForeignKeySchemaCardinalityInferer())
        {
        }

        public GrainAnalyzer(SchemaCatalog catalog, ISchemaCardinalityInferer inferer)
        {
            _catalog = catalog;
            _inferer = inferer;
        }

        public GrainUnit GetUnit(string alias) =>
            TryGetUnit(alias, out var unit)
                ? unit
                : throw new InvalidOperationException(
                    $"Alias '{alias}' nije poznat analyzer-u (nije prošao kroz Scan/Join čvor).");

        public bool TryGetUnit(string alias, out GrainUnit unit) => _unitsByAlias.TryGetValue(alias, out unit!);

        public GrainDescriptor Analyze(RelNode node)
        {
            if (_grainByNode.TryGetValue(node, out var cached)) return cached;

            var grain = node switch
            {
                ScanNode scan => AnalyzeScan(scan),
                JoinNode join => AnalyzeJoin(join),
                FilterNode filter => Analyze(filter.Input),
                // §5: projekcija sama po sebi ne menja grain (problem 3)
                ProjectNode project => Analyze(project.Input),
                AggregateNode agg => AnalyzeAggregate(agg),
                _ => throw new NotSupportedException($"Grain analiza nije definisana za {node.GetType().Name}")
            };
            _grainByNode[node] = grain;
            return grain;
        }

        private GrainDescriptor AnalyzeScan(ScanNode scan)
        {
            GetTable(scan.TableName); // jasna greška ako tabela ne postoji u katalogu
            var unit = new GrainUnit { TableName = scan.TableName, Alias = scan.Alias, ParentUnit = null };
            _unitsByAlias[scan.Alias ?? scan.TableName] = unit;
            // ISTA instanca ide i u registar i u grain (problem 1)
            return GrainDescriptor.Root(unit);
        }

        private GrainDescriptor AnalyzeJoin(JoinNode join)
        {
            var leftGrain = Analyze(join.Left);

            if (join.Right is not ScanNode rightScan)
                throw new NotSupportedException("Desna strana JOIN-a mora biti ScanNode za sada.");

            var newAlias = rightScan.Alias ?? rightScan.TableName;
            var (existingUnit, existingColumn, newColumn) = ResolveJoinColumns(join.On, newAlias);

            var (existingToNew, newToExisting) =
                ResolveJoinCardinality(existingUnit, existingColumn, rightScan.TableName, newColumn);

            var newUnit = new GrainUnit
            {
                TableName = rightScan.TableName,
                Alias = rightScan.Alias,
                ParentUnit = existingUnit,
                FromParent = existingToNew,
                ToParent = newToExisting
            };
            _unitsByAlias[newAlias] = newUnit;

            // Samo Many grana proširuje grain; One/Opt je funkcionalno određena
            // postojećom jedinicom (ali ostaje u stablu zbog ToParent/FromParent).
            return existingToNew.Kind == CardinalityKind.Many ? leftGrain.Extend(newUnit) : leftGrain;
        }

        // Čisto sintaksno (ne treba katalog): nalazi koja strana ON uslova je NOVA
        // tabela, a koja je već spojena (problem 7: existing/new umesto parent/child;
        // problem 8: tačno jedna strana mora biti nova tabela).
        private (GrainUnit ExistingUnit, string ExistingColumn, string NewColumn) ResolveJoinColumns(Expr on, string newTableAlias)
        {
            if (on is not Comparison cmp)
                throw new NotSupportedException("ON uslov mora biti prosto poređenje za sada.");

            var left = cmp.Left as ColumnRef ?? throw new NotSupportedException("ON uslov mora porediti kolone.");
            var right = cmp.Right as ColumnRef ?? throw new NotSupportedException("ON uslov mora porediti kolone.");

            var leftAlias = left.Table ?? throw new NotSupportedException("ON uslov mora koristiti prefiksovane kolone (alias.kolona) za sada.");
            var rightAlias = right.Table ?? throw new NotSupportedException("ON uslov mora koristiti prefiksovane kolone (alias.kolona) za sada.");

            var leftIsNew = string.Equals(leftAlias, newTableAlias, StringComparison.OrdinalIgnoreCase);
            var rightIsNew = string.Equals(rightAlias, newTableAlias, StringComparison.OrdinalIgnoreCase);

            if (leftIsNew == rightIsNew)
                throw new NotSupportedException(
                    $"ON uslov mora povezivati novu tabelu '{newTableAlias}' sa već spojenom — " +
                    $"dobijeno '{leftAlias}.{left.Column} = {rightAlias}.{right.Column}'.");

            var (existingRef, existingAlias, newRef) = leftIsNew
                ? (right, rightAlias, left)
                : (left, leftAlias, right);

            if (!_unitsByAlias.TryGetValue(existingAlias, out var existingUnit))
                throw new NotSupportedException(
                    $"Alias '{existingAlias}' u ON uslovu ne postoji među već spojenim tabelama.");

            return (existingUnit, existingRef.Column, newRef.Column);
        }

        // Nalazi FK koji odgovara ON uslovu i traži OBA smera od inferera iz Koraka 4
        // (problem 6: jedno pravilo, jedno mesto — nosi i EvidenceLevel).
        // Ako FK ne postoji, glasno bacamo izuzetak umesto da nagađamo.
        private (CardinalityFact ExistingToNew, CardinalityFact NewToExisting) ResolveJoinCardinality(
            GrainUnit existingUnit, string existingColumn, string newTableName, string newColumn)
        {
            var existingTable = GetTable(existingUnit.TableName);
            var newTable = GetTable(newTableName);

            // (a) nova tabela nosi FK ka postojećoj
            var newCarriesFk = newTable.ForeignKeys
                .Where(fk => IsSingleColumnFk(fk)
                    && Same(fk.FromColumns[0], newColumn)
                    && Same(fk.ToTable, existingTable.Name)
                    && Same(fk.ToColumns[0], existingColumn))
                .ToList();

            // (b) postojeća tabela nosi FK ka novoj
            var existingCarriesFk = existingTable.ForeignKeys
                .Where(fk => IsSingleColumnFk(fk)
                    && Same(fk.FromColumns[0], existingColumn)
                    && Same(fk.ToTable, newTable.Name)
                    && Same(fk.ToColumns[0], newColumn))
                .ToList();

            var total = newCarriesFk.Count + existingCarriesFk.Count;
            if (total == 0)
                throw new NotSupportedException(
                    $"Nije nađen FK odnos između '{existingTable.Name}' i '{newTable.Name}' preko " +
                    $"'{existingColumn}'/'{newColumn}' — kardinalnost se ne može odrediti za sada.");
            if (total > 1)
                throw new NotSupportedException(
                    $"Dvosmislen FK odnos između '{existingTable.Name}' i '{newTable.Name}' preko " +
                    $"'{existingColumn}'/'{newColumn}'.");

            if (newCarriesFk.Count == 1)
            {
                var fk = newCarriesFk[0];
                return (_inferer.InferFromForeignKey(fk, _catalog, ForeignKeyDirection.ParentToChild),
                        _inferer.InferFromForeignKey(fk, _catalog, ForeignKeyDirection.ChildToParent));
            }
            else
            {
                var fk = existingCarriesFk[0];
                return (_inferer.InferFromForeignKey(fk, _catalog, ForeignKeyDirection.ChildToParent),
                        _inferer.InferFromForeignKey(fk, _catalog, ForeignKeyDirection.ParentToChild));
            }
        }

        private GrainDescriptor AnalyzeAggregate(AggregateNode agg)
        {
            // Bez ovoga je registar aliasa prazan ako niko nije obišao ulaz (problem 2)
            Analyze(agg.Input);

            // Problem 4: SVI ključevi, ne samo prvi; jasna greška za sve što nije kolona.
            // PRETPOSTAVKA (nasleđena iz specifikacije, ne proverava se): GROUP BY po
            // koloni tabele X vraća grain na X.
            var units = new List<GrainUnit>();
            foreach (var key in agg.GroupKeys)
            {
                if (key is not ColumnRef column)
                    throw new NotSupportedException(
                        $"GROUP BY ključ mora biti kolona (alias.kolona) za sada, dobijeno: {key.GetType().Name}.");

                var alias = column.Table ?? throw new NotSupportedException(
                    "GROUP BY kolona bez prefiksa tabele nije podržana za grain resolveovanje.");

                var unit = GetUnit(alias);
                if (!units.Contains(unit)) units.Add(unit);
            }

            // Prazna lista ključeva (agregat bez GROUP BY) = jedan red = prazan proizvod
            return new GrainDescriptor { Units = units };
        }

        // Case-insensitive pronalaženje tabele (problem 9, analyzer deo)
        private TableInfo GetTable(string name)
        {
            if (_catalog.Tables.TryGetValue(name, out var exact)) return exact;

            var match = _catalog.Tables.Values
                .FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

            return match ?? throw new InvalidOperationException($"Tabela '{name}' ne postoji u katalogu.");
        }

        private static bool IsSingleColumnFk(ForeignKeyInfo fk) =>
            fk.FromColumns.Count == 1 && fk.ToColumns.Count == 1;

        private static bool Same(string a, string b) =>
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
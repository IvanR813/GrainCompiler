using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Rewrite;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Core.Pipeline
{
    /// <param name="Table">Alias tabele čiji redovi mogu da nestanu.</param>
    /// <param name="Because">Tabele u kojima red možda nema para.</param>
    /// <param name="Lost">Koliko redova nestaje u trenutnim podacima (0 = za sada nijedan, ali ništa to ne sprečava).</param>
    /// <param name="Total">Koliko redova te tabele prolazi njene sopstvene WHERE uslove.</param>
    /// <param name="Example">Jedan red koji nestaje, npr. "id = 3, name = Jelena".</param>
    public sealed record LossNote(string Block, string Table, IReadOnlyList<string> Because, long Lost, long Total, string? Example);

    /// <summary>
    /// Suprotna greška od fan-out-a: INNER JOIN tiho izbacuje redove bez para. "Ukupan promet po regionu" posle
    /// spoja sa uplatama više ne sadrži porudžbine koje nisu plaćene.
    ///
    /// Ovo je uvek samo NAPOMENA. Izbacivanje je često baš ono što je autor hteo ("samo kupci sa uplatom"), a iz
    /// teksta upita se to ne vidi. Zato se ne menjaju ni presuda, ni izlazni kod, ni upit.
    ///
    /// Dva koraka:
    ///  1. dokaz iz stranih ključeva: ako svaki red SIGURNO ima para, nema ni napomene;
    ///  2. inače se u podacima prebroji koliko redova zaista nestaje i pokaže se jedan.
    /// </summary>
    public static class LossAnalyzer
    {
        public static IReadOnlyList<LossNote> Analyze(SqliteConnection db, IReadOnlyList<AnalyzedBlock> blocks)
        {
            var notes = new List<LossNote>();
            var broken = BrokenParents(db);
            for (var i = 0; i < blocks.Count; i++)
            {
                var parts = PlanParts.Of(blocks[i].Plan);
                var joins = Conjuncts.Flatten(parts.Joins);
                if (joins.Count == 1) continue;

                var facts = QueryFacts.From(parts.Input, blocks[i].Catalog);
                foreach (var alias in InterestingTables(blocks[i], parts, facts))
                {
                    // Desna strana LEFT JOIN-a: autor je već razmišljao o redovima bez para.
                    if (joins.Any(j => j.Kind == JoinKind.Left && Same(Alias(j.Table), alias))) continue;

                    var because = TablesWithoutGuaranteedMatch(alias, joins, facts, broken);
                    if (because.Count == 0) continue;
                    if (Count(db, blocks, i, parts, facts, alias, because) is { } note) notes.Add(note);
                }
            }
            return notes;
        }

        /// <summary>
        /// Tabele na koje pokazuje bar jedan strani ključ bez para. SQLite strane ključeve proverava samo ako je to
        /// uključeno u konekciji koja upisuje, pa deklarisan ključ sam po sebi ne garantuje da par postoji.
        /// Null = provera nije uspela (npr. strani ključ ka nepostojećoj tabeli), pa se ne veruje nijednom.
        /// </summary>
        private static HashSet<string>? BrokenParents(SqliteConnection db)
        {
            try
            {
                return ResultSet.Run(db, "PRAGMA foreign_key_check").Rows
                    .Select(r => r[2]!.ToString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (SqliteException) { return null; }
        }

        /// Gubitak je bitan samo za tabele koje se vide u rezultatu: ključevi grupe, mere, ili (bez agregata) izlazne kolone.
        private static IEnumerable<string> InterestingTables(AnalyzedBlock block, PlanParts parts, QueryFacts facts)
        {
            var columns = (parts.Aggregate?.GroupKeys ?? parts.Project.Items.OfType<ExprOutput>().Select(i => i.Expr))
                .SelectMany(e => Conjuncts.ColumnsOf(e, facts) ?? []).Select(c => c.Table!);
            var measures = block.Verdicts.SelectMany(v => v.MeasureTables ?? []);
            return columns.Concat(measures).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Kreće od jedne tabele i dodaje nove dokle god strani ključ garantuje da par postoji:
        /// orders.customer_id je NOT NULL i pokazuje na customer(id), pa svaka porudžbina ima kupca.
        /// Vraća INNER JOIN tabele do kojih se tako ne može stići.
        /// </summary>
        private static List<string> TablesWithoutGuaranteedMatch(
            string start, List<(ScanNode Table, JoinKind Kind, List<Expr> On)> joins, QueryFacts facts,
            HashSet<string>? broken)
        {
            // LEFT JOIN nikad ne izbacuje redove leve strane, pa se njegove tabele i uslovi ne gledaju.
            var inner = joins.Where(j => j.Kind == JoinKind.Inner).ToList();
            var open = inner.SelectMany(j => j.On).ToList();          // uslovi koje još nismo objasnili
            var reached = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start };
            var waiting = inner.Select(j => Alias(j.Table)).Where(a => !Same(a, start)).ToList();

            bool changed;
            do
            {
                changed = false;
                foreach (var target in waiting.ToList())
                {
                    foreach (var from in reached.ToList())
                    {
                        if (broken is null || broken.Contains(facts.Tables[target].Name)) continue;
                        if (FindForeignKeyJoin(from, target, open, facts) is not { } used) continue;
                        foreach (var condition in used) open.Remove(condition);
                        reached.Add(target);
                        waiting.Remove(target);
                        changed = true;
                        break;
                    }
                }
            } while (changed);

            // Neobjašnjen uslov (npr. "AND p.method = 'kes'" u ON delu) može da izbaci red i kad par postoji.
            var result = waiting.ToList();
            foreach (var condition in open)
            {
                var tables = Conjuncts.TablesOf(condition, facts) ?? [];
                if (tables.Overlaps(waiting)) continue;   // tabela iz ovog uslova je već prijavljena
                result.AddRange(tables.Where(t => !result.Contains(t, StringComparer.OrdinalIgnoreCase)));
            }
            return result;
        }

        /// ON uslovi koji zajedno čine baš strani ključ "from → target"; null ako takvog ključa nema.
        private static List<Expr>? FindForeignKeyJoin(string from, string target, List<Expr> open, QueryFacts facts)
        {
            var source = facts.Tables[from];
            foreach (var key in source.ForeignKeys)
            {
                if (!Same(key.ToTable, facts.Tables[target].Name) || key.ToColumns.Count != key.FromColumns.Count) continue;
                if (key.FromColumns.Any(c => source.FindColumn(c) is not { IsNullable: false })) continue;   // NULL nema para

                var used = new List<Expr>();
                for (var i = 0; i < key.FromColumns.Count; i++)
                {
                    var condition = open.FirstOrDefault(e => IsEquality(e, from, key.FromColumns[i], target, key.ToColumns[i], facts));
                    if (condition is not null) used.Add(condition);
                }
                if (used.Count == key.FromColumns.Count) return used;
            }
            return null;
        }

        private static bool IsEquality(Expr e, string tableA, string columnA, string tableB, string columnB, QueryFacts facts)
        {
            if (e is not Comparison { Op: "=", Left: ColumnRef l, Right: ColumnRef r }) return false;
            if (facts.Resolve(l) is not { } left || facts.Resolve(r) is not { } right) return false;
            bool Is(ColumnRef c, string table, string column) => Same(c.Table!, table) && Same(c.Column, column);
            return (Is(left, tableA, columnA) && Is(right, tableB, columnB)) || (Is(right, tableA, columnA) && Is(left, tableB, columnB));
        }

        /// <summary>
        /// SELECT ... FROM customer AS c WHERE (uslovi samo nad c) AND c.rowid NOT IN (SELECT c.rowid FROM ceo spoj)
        /// WHERE uslovi nad drugim tabelama se ne gledaju: oni su namerno izbacivanje, a ne posledica spoja.
        /// </summary>
        private static LossNote? Count(SqliteConnection db, IReadOnlyList<AnalyzedBlock> blocks, int index, PlanParts parts,
                                       QueryFacts facts, string alias, IReadOnlyList<string> because)
        {
            var table = facts.Tables[alias];
            var a = SqlWriter.Name(alias);
            var identity = table.IsDerived || table.PrimaryKey.Count > 0
                ? table.Keys.FirstOrDefault(k => k.Proven && k.Columns.Count > 0 && k.Columns.All(c => !table.FindColumn(c)!.IsNullable))?.Columns
                : null;
            if (identity is null && table.IsDerived) return null;   // red međurezultata bez ključa ne može da se prepozna
            var id = identity is null ? $"{a}.rowid" : "(" + string.Join(", ", identity.Select(c => $"{a}.{SqlWriter.Name(c)}")) + ")";

            var own = parts.Filter is null ? [] : Conjuncts.Split(parts.Filter.Predicate)
                .Where(e => Conjuncts.TablesOf(e, facts) is { Count: 1 } t && t.Contains(alias)).Select(SqlWriter.Expr).ToList();
            var from = $"FROM {SqlWriter.Name(table.Name)} AS {a}";
            var where = own.Count == 0 ? "" : " AND " + string.Join(" AND ", own);
            var lostRows = $"{from} WHERE {id} NOT IN (SELECT {id.Trim('(', ')')} FROM {SqlWriter.From(parts.Joins)}){where}";

            ResultSet Run(string sql) => ResultSet.Run(db, QueryComposer.With(blocks.Take(index).ToList(), b => SqlWriter.Query(b.Plan), sql));

            var total = (long)Run($"SELECT COUNT(*) {from} WHERE 1 = 1{where}").Rows[0][0]!;
            var lost = (long)Run($"SELECT COUNT(*) {lostRows}").Rows[0][0]!;
            string? example = null;
            if (lost > 0)
            {
                var shown = table.Columns.Take(3).ToList();
                var row = Run($"SELECT {string.Join(", ", shown.Select(c => $"{a}.{SqlWriter.Name(c.Name)}"))} {lostRows} LIMIT 1").Rows[0];
                example = string.Join(", ", shown.Select((c, i) => $"{c.Name} = {row[i] ?? "NULL"}"));
            }
            return new LossNote(blocks[index].Source.Label, alias, because, lost, total, example);
        }

        private static string Alias(ScanNode scan) => scan.Alias ?? scan.TableName;
        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}

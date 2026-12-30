using SqlParser;
using SqlParser.Ast;

namespace GrainCompiler.Core.Frontend
{
    /// <summary>
    /// Jedan SELECT iz upita: WITH deo, podupit iz FROM/JOIN dela, ili glavni upit.
    /// U svom FROM delu ima samo imena (tabela ili ranijih blokova), nikad ugnežđen SELECT.
    /// </summary>
    /// <param name="Name">Ime pod kojim kasniji blokovi čitaju rezultat ovog bloka.</param>
    /// <param name="Label">Kako se blok zove u objašnjenju za korisnika.</param>
    /// <param name="ColumnNames">Imena iz "WITH a(x, y) AS ..."; null ako nisu navedena.</param>
    public sealed record QueryBlock(string Name, string Label, Statement.Select Statement,
                                    IReadOnlyList<string>? ColumnNames, bool IsMain)
    {
        /// ORDER BY, LIMIT i OFFSET glavnog upita; null ako ih nema.
        public Presentation? Presentation { get; init; }
    }

    /// <summary>
    /// Kako se prikazuju redovi koje je upit već izračunao. Ne menja nijednu vrednost, pa se drži odvojeno od plana.
    /// </summary>
    /// <param name="Suffix">Tekst koji se dodaje na kraj upita ("ORDER BY 2 DESC\nLIMIT 5").</param>
    /// <param name="HiddenColumns">
    /// Koliko poslednjih kolona u planu postoji samo zbog sortiranja. U proveri se porede, u konačnom upitu ih nema.
    /// </param>
    /// <param name="CutsRows">Ima li LIMIT-a. Tada se originalni tekst ne može direktno porediti sa tačnim rezultatom.</param>
    public sealed record Presentation(string Suffix, int HiddenColumns, bool CutsRows);

    /// <summary>
    /// Rastavlja upit na blokove, redom kojim zavise jedan od drugog (glavni upit je poslednji):
    ///
    ///   WITH a AS (S1) SELECT ... FROM t JOIN (S2) d ON ...
    ///   → a: S1;   d_podupit: S2;   glavni: SELECT ... FROM t JOIN d_podupit AS d ON ...
    ///
    /// Podupit u FROM delu znači isto što i WITH deo koji se koristi jednom, pa ga pretvaramo u njega.
    /// Posle ovoga svaki blok ima oblik koji RelNodeBuilder već razume.
    /// </summary>
    public sealed class BlockSplitter
    {
        public const string MainName = "glavni_upit";

        private readonly List<QueryBlock> _blocks = [];
        private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

        public static IReadOnlyList<QueryBlock> Split(Statement statement)
        {
            if (statement is not Statement.Select select)
                throw new NotSupportedException($"Podržan je samo SELECT, dobijeno: {statement.GetType().Name}");

            var splitter = new BlockSplitter();
            var query = select.Query;

            if (query.With is not null)
            {
                if (query.With.Recursive)
                    throw new NotSupportedException("Rekurzivni WITH nije podržan.");
                foreach (var cte in query.With.CteTables)
                    splitter.AddCte(cte);
                query = query with { With = null };
            }

            var main = splitter.LiftSubqueries(query);
            splitter._blocks.Add(new QueryBlock(MainName, "glavni upit", new Statement.Select(main), null, IsMain: true));
            return splitter._blocks;
        }

        private void AddCte(CommonTableExpression cte)
        {
            var name = cte.Alias.Name.Value;
            if (!_names.Add(name))
                throw new NotSupportedException($"WITH deo '{name}' je naveden dva puta.");

            // Prvo podupiti iz tela, da bi u listi stajali PRE bloka koji ih koristi.
            var body = LiftSubqueries(cte.Query);
            var columnNames = cte.Alias.Columns?.Select(c => c.Value).ToList();
            _blocks.Add(new QueryBlock(name, $"WITH {name}", new Statement.Select(body), columnNames, IsMain: false));
        }

        /// Vraća isti upit, u kom je svaki "(SELECT ...) alias" iz FROM i JOIN dela zamenjen imenom novog bloka.
        private Query LiftSubqueries(Query query)
        {
            if (query.With is not null)
                throw new NotSupportedException("WITH unutar podupita ili drugog WITH dela nije podržan.");
            if (query.Body is not SetExpression.SelectExpression body)
                throw new NotSupportedException($"Podržan je samo SELECT (bez UNION/INTERSECT), dobijeno: {query.Body.GetType().Name}");
            if (body.Select.From is null)
                return query;   // SELECT bez FROM: builder daje jasnu grešku

            var from = new Sequence<TableWithJoins>();
            foreach (var item in body.Select.From)
            {
                var joins = new Sequence<Join>();
                var relation = Lift(item.Relation);   // redom kao u tekstu, da blokovi imaju prirodan redosled
                foreach (var join in item.Joins ?? [])
                    joins.Add(join with { Relation = Lift(join.Relation) });
                from.Add(item with { Relation = relation, Joins = joins.Count == 0 ? null : joins });
            }

            return query with { Body = new SetExpression.SelectExpression(body.Select with { From = from }) };
        }

        private TableFactor? Lift(TableFactor? relation)
        {
            if (relation is not TableFactor.Derived derived)
                return relation;
            if (derived.Lateral)
                throw new NotSupportedException("LATERAL podupit nije podržan.");
            if (derived.Alias is null)
                throw new NotSupportedException("Podupit u FROM delu mora imati alias.");

            var alias = derived.Alias.Name.Value;
            var name = alias + "_podupit";
            for (var i = 2; !_names.Add(name); i++)
                name = $"{alias}_podupit{i}";

            var body = LiftSubqueries(derived.SubQuery);
            var columnNames = derived.Alias.Columns?.Select(c => c.Value).ToList();
            _blocks.Add(new QueryBlock(name, $"podupit {alias}", new Statement.Select(body), columnNames, IsMain: false));
            return TableNamed(name, alias);
        }

        /// SqlParserCS ne dozvoljava da se alias tabele postavi spolja, pa čvor dobijamo parsiranjem.
        private static TableFactor TableNamed(string name, string alias)
        {
            var sql = $"SELECT 1 FROM {Quote(name)} AS {Quote(alias)}";
            var select = (Statement.Select)new SqlFrontend().Parse(sql);
            return ((SetExpression.SelectExpression)select.Query.Body).Select.From![0].Relation!;
        }

        private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    }
}

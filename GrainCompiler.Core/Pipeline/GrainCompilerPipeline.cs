using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using GrainCompiler.Core.Rewrite;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;
using SqlParser;
using SqlParser.Ast;

namespace GrainCompiler.Core.Pipeline
{
    /// Tri režima iz §10 specifikacije.
    public enum CompileMode
    {
        /// <summary>Prijavi i objasni; ništa ne menjaj.</summary>
        Explain,
        /// <summary>Kao Explain, plus proveren ispravljen upit.</summary>
        Repair,
        /// <summary>Odbij svaki upit za koji nije dokazano da je bezbedan.</summary>
        Reject
    }

    public enum CompileStatus
    {
        /// <summary>Svi agregati dokazano bezbedni.</summary>
        Safe,
        /// <summary>Bar jedan agregat ima fan-out.</summary>
        Hazard,
        /// <summary>Nema fan-out-a, ali za bar jedan agregat ne znamo šta je mera.</summary>
        Unknown,
        /// <summary>Upit je ispravan SQL, ali je van V1 fragmenta.</summary>
        Unsupported,
        /// <summary>Upit nije ispravan (sintaksa, nepostojeća kolona...).</summary>
        Invalid
    }

    public sealed record CandidateCheck(RewriteCandidate Candidate, VerificationOutcome Outcome);

    public sealed class CompileResult
    {
        public required string Sql { get; init; }
        public required CompileStatus Status { get; init; }
        public string? Error { get; init; }
        public IReadOnlyList<AggregateVerdict> Verdicts { get; init; } = [];

        /// Blokovi upita redom (WITH delovi, podupiti, glavni upit). Upit bez njih ima tačno jedan blok.
        public IReadOnlyList<AnalyzedBlock> Blocks { get; init; } = [];

        /// Provera ORIGINALNOG upita prema oraklu. Kontraprimer ovde pokazuje grešku na konkretnim podacima.
        public VerificationOutcome? OriginalCheck { get; init; }

        public IReadOnlyList<CandidateCheck> Candidates { get; init; } = [];
        public IReadOnlyList<RewriteResult> NotApplicable { get; init; } = [];

        /// Kandidat koji je prošao proveru: prvi redom strategija, ili najjeftiniji ako je uključen izbor po ceni.
        public CandidateCheck? Chosen { get; init; }

        /// Kako je izabrano po ceni (null ako izbor po ceni nije uključen ili nijedan kandidat nije prošao).
        public CostChoice? Cost { get; init; }

        /// Redovi koji nestaju zbog INNER JOIN-a. Samo napomena: ne utiče na Status ni na izlazni kod.
        public IReadOnlyList<LossNote> LossNotes { get; init; } = [];

        /// Ključevi uz koje fan-out-a ne bi bilo, sa odgovorom podataka da li zaista važe.
        public IReadOnlyList<KeySuggestion> KeySuggestions { get; init; } = [];

        /// Bar jedna presuda "bezbedno" zavisi od ključa koji je samo VIĐEN u podacima.
        public bool ReliesOnObservedKey =>
            Verdicts.Any(v => v.Assumptions.Any(s => s.Key.Evidence == EvidenceLevel.Observed));
        public int DatabasesPerCheck { get; init; }

        /// Izlazni kod za komandnu liniju i CI: 0 = u redu, 1 = problem, 2 = odbijeno, 3 = nepodržano, 4 = neispravno.
        public int ExitCode(CompileMode mode) => Status switch
        {
            CompileStatus.Invalid => 4,
            CompileStatus.Unsupported => 3,
            // Reject je strog režim: "tako je u današnjim podacima" nije dovoljan dokaz.
            CompileStatus.Safe when mode == CompileMode.Reject && ReliesOnObservedKey => 2,
            CompileStatus.Safe => 0,
            _ when mode == CompileMode.Reject => 2,
            _ when mode == CompileMode.Repair && Chosen is not null => 0,
            _ => 1
        };
    }

    public sealed class PipelineOptions
    {
        /// Koliko nasumičnih baza se proba po proveri.
        public int Databases { get; init; } = 200;
        public int Seed { get; init; } = 1;

        /// Traži ključeve i u podacima (nivo dokaza Observed).
        public bool DiscoverKeys { get; init; }

        /// Ključevi koje tvrdi korisnik: ime tabele → lista ključeva, svaki je niz kolona (nivo Declared).
        public IReadOnlyDictionary<string, IReadOnlyList<string[]>>? DeclaredKeys { get; init; }

        /// Prijavi redove koje INNER JOIN izbacuje (napomena; pokreće po dva upita nad pravom bazom).
        public bool ReportLostRows { get; init; } = true;

        /// Među proverenim kandidatima biraj najjeftiniji umesto prvog.
        public bool ChooseByCost { get; init; }

        /// Redosled je i redosled prednosti: prvi kandidat koji prođe proveru se bira.
        /// Pre-agregacija je prva jer je obično brža; izbacivanje duplikata je rezerva koja uvek radi.
        public IReadOnlyList<IRewriter> Rewriters { get; init; } =
            [new SemiJoinRewriter(), new PreAggregationRewriter(), new DedupRewriter()];
    }

    /// <summary>
    /// Jedina klasa koja zna za sve module. Redom: parsiranje → provera u SQLite-u → blokovi → presude →
    /// (ako ima fan-out-a) orakl i provera originala → kandidati → provera kandidata → izbor.
    /// Svaki korak koji ne uspe pretvara se u odgovarajući status, nikad u tihi prolaz.
    /// </summary>
    public sealed class GrainCompilerPipeline
    {
        private readonly PipelineOptions _options;

        public GrainCompilerPipeline(PipelineOptions? options = null)
        {
            _options = options ?? new PipelineOptions();
        }

        public CompileResult Compile(SqliteConnection db, string sql)
        {
            // 1. Parsiranje: tačno jedan iskaz.
            Statement statement;
            try
            {
                statement = new SqlFrontend().Parse(sql);
            }
            catch (ParserException e) { return Fail(CompileStatus.Invalid, e.Message); }
            catch (NotSupportedException e) { return Fail(CompileStatus.Unsupported, e.Message); }

            // 2. Da li upit uopšte važi za ovu bazu (kolone, tabele). Tek posle Parse - vidi QueryValidator.
            try
            {
                QueryValidator.EnsureValid(db, sql);
            }
            catch (InvalidOperationException e) { return Fail(CompileStatus.Invalid, e.Message); }

            // 3. Blokovi, plan i presude svakog bloka.
            SchemaCatalog catalog;
            IReadOnlyList<AnalyzedBlock> blocks;
            try
            {
                catalog = SchemaCatalog.FromSqlite(db);
                if (_options.DiscoverKeys || _options.DeclaredKeys is not null)
                    catalog = KeyDiscovery.Discover(db, catalog, _options.DeclaredKeys, _options.DiscoverKeys);
                blocks = QueryAnalyzer.Analyze(statement, catalog);
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
            {
                return Fail(CompileStatus.Unsupported, e.Message);
            }

            var verdicts = blocks.SelectMany(b => b.Verdicts).ToList();
            var status = verdicts.Any(v => v.Kind == VerdictKind.FanOut) ? CompileStatus.Hazard
                       : verdicts.Any(v => v.Kind == VerdictKind.Unknown) ? CompileStatus.Unknown
                       : CompileStatus.Safe;

            var lossNotes = _options.ReportLostRows ? LossAnalyzer.Analyze(db, blocks) : [];

            if (status != CompileStatus.Hazard)
                return new CompileResult { Sql = sql, Status = status, Verdicts = verdicts, Blocks = blocks, LossNotes = lossNotes };

            // 4. Orakl i provera originala: konkretni podaci na kojima se vidi greška.
            var verifier = new Verifier(new TestDatabaseFactory(db, catalog),
                                        new Oracle(blocks),
                                        catalog, _options.Databases, _options.Seed, new QueryShape(blocks, sql));
            // Uz LIMIT se poredi ceo rezultat, pre odsecanja: koji red upada u prvih N zavisi i od slučajnog redosleda
            // među jednakima. Bez LIMIT-a se poredi tekst tačno kako je napisan (redosled redova se ne gleda).
            var presentation = blocks[^1].Source.Presentation;
            var originalText = presentation is null or { CutsRows: false, HiddenColumns: 0 }
                ? sql
                : QueryComposer.Compose(blocks, b => SqlWriter.Query(b.Plan), forCheck: true);
            var originalCheck = verifier.Check(originalText);

            // 5. Kandidati, svaki proveren na ISTIM bazama.
            var (proposed, notApplicable) = BlockRepair.Propose(blocks, _options.Rewriters);
            var candidates = proposed.Select(c => new CandidateCheck(c, verifier.Check(c.CheckedSql))).ToList();

            // 6. Izbor. Cena se gleda SAMO među kandidatima koji su prošli proveru.
            var cost = _options.ChooseByCost ? CostModel.Choose(db, candidates) : null;
            var chosen = cost?.Candidate
                         ?? candidates.FirstOrDefault(c => c.Outcome.Status == VerificationStatus.Pass);

            return new CompileResult
            {
                Sql = sql,
                Status = status,
                Verdicts = verdicts,
                Blocks = blocks,
                Cost = cost,
                LossNotes = lossNotes,
                KeySuggestions = KeyAdvisor.Suggest(db, blocks),
                OriginalCheck = originalCheck,
                Candidates = candidates,
                NotApplicable = notApplicable,
                Chosen = chosen,
                DatabasesPerCheck = _options.Databases
            };

            CompileResult Fail(CompileStatus failStatus, string message) =>
                new() { Sql = sql, Status = failStatus, Error = message };
        }
    }
}

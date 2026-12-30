using GrainCompiler.Core.Catalog;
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

        /// Provera ORIGINALNOG upita prema oraklu. Kontraprimer ovde pokazuje grešku na konkretnim podacima.
        public VerificationOutcome? OriginalCheck { get; init; }

        public IReadOnlyList<CandidateCheck> Candidates { get; init; } = [];
        public IReadOnlyList<RewriteResult> NotApplicable { get; init; } = [];

        /// Prvi kandidat (redom strategija) koji je prošao proveru.
        public CandidateCheck? Chosen { get; init; }
        public int DatabasesPerCheck { get; init; }

        /// Izlazni kod za komandnu liniju i CI: 0 = u redu, 1 = problem, 2 = odbijeno, 3 = nepodržano, 4 = neispravno.
        public int ExitCode(CompileMode mode) => Status switch
        {
            CompileStatus.Invalid => 4,
            CompileStatus.Unsupported => 3,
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

        /// Redosled je i redosled prednosti: prvi kandidat koji prođe proveru se bira.
        /// Pre-agregacija je prva jer je obično brža; izbacivanje duplikata je rezerva koja uvek radi.
        public IReadOnlyList<IRewriter> Rewriters { get; init; } =
            [new SemiJoinRewriter(), new PreAggregationRewriter(), new DedupRewriter()];
    }

    /// <summary>
    /// Jedina klasa koja zna za sve module. Redom: parsiranje → provera u SQLite-u → plan → presude →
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

            // 2. Da li upit uopšte važi za ovu bazu (kolone, tabele). Tek posle Parse — vidi QueryValidator.
            try
            {
                QueryValidator.EnsureValid(db, sql);
            }
            catch (InvalidOperationException e) { return Fail(CompileStatus.Invalid, e.Message); }

            // 3. Plan i presude.
            RelNode plan;
            SchemaCatalog catalog;
            IReadOnlyList<AggregateVerdict> verdicts;
            try
            {
                plan = new RelNodeBuilder().Build(statement);
                catalog = SchemaCatalog.FromSqlite(db);
                verdicts = new HazardDetector().Detect(plan, catalog);
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
            {
                return Fail(CompileStatus.Unsupported, e.Message);
            }

            var status = verdicts.Any(v => v.Kind == VerdictKind.FanOut) ? CompileStatus.Hazard
                       : verdicts.Any(v => v.Kind == VerdictKind.Unknown) ? CompileStatus.Unknown
                       : CompileStatus.Safe;

            if (status != CompileStatus.Hazard)
                return new CompileResult { Sql = sql, Status = status, Verdicts = verdicts };

            // 4. Orakl i provera originala: konkretni podaci na kojima se vidi greška.
            var verifier = new Verifier(new TestDatabaseFactory(db, catalog),
                                        new Oracle(statement, plan, catalog),
                                        catalog, _options.Databases, _options.Seed);
            var originalCheck = verifier.Check(sql);

            // 5. Kandidati, svaki proveren na ISTIM bazama.
            var context = RewriteContext.Create(plan, catalog, verdicts);
            var candidates = new List<CandidateCheck>();
            var notApplicable = new List<RewriteResult>();

            foreach (var rewriter in _options.Rewriters)
            {
                var result = rewriter.Rewrite(context);
                if (result.Candidate is null)
                    notApplicable.Add(result);
                else
                    candidates.Add(new CandidateCheck(result.Candidate, verifier.Check(result.Candidate.Sql)));
            }

            return new CompileResult
            {
                Sql = sql,
                Status = status,
                Verdicts = verdicts,
                OriginalCheck = originalCheck,
                Candidates = candidates,
                NotApplicable = notApplicable,
                Chosen = candidates.FirstOrDefault(c => c.Outcome.Status == VerificationStatus.Pass),
                DatabasesPerCheck = _options.Databases
            };

            CompileResult Fail(CompileStatus failStatus, string message) =>
                new() { Sql = sql, Status = failStatus, Error = message };
        }
    }
}

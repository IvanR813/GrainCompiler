using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Pipeline;

namespace GrainCompiler.Core.Explain
{
    /// <summary>
    /// Isti rezultat kao ExplainFormatter, ali kao JSON - za CI, editor ili skriptu koja broji nalaze (S10).
    /// </summary>
    public static class JsonReport
    {
        public static string Write(CompileResult result, CompileMode mode)
        {
            var report = new
            {
                status = result.Status.ToString(),
                exitCode = result.ExitCode(mode),
                error = result.Error,
                verdicts = result.Verdicts.Select(v => new
                {
                    block = v.Block,
                    aggregate = SqlWriter.Aggregate(v.Aggregate),
                    kind = v.Kind.ToString(),
                    multipliedBy = v.MultipliedBy,
                    explanation = v.Explanation,
                    steps = v.Steps.Select(s => new { table = s.Alias, key = s.Key.Columns, evidence = s.Key.Evidence.ToString(), because = s.Because })
                }),
                counterexample = result.OriginalCheck?.Counterexample is { } c
                    ? new { data = c.Data, expected = c.Expected.ToString(), actual = c.Actual.ToString() }
                    : null,
                lostRows = result.LossNotes.Select(n => new { table = n.Table, because = n.Because, lost = n.Lost, total = n.Total, example = n.Example }),
                keySuggestions = result.KeySuggestions.Select(s => new
                {
                    table = s.Table, columns = s.Columns, support = s.Support.ToString(), evidence = s.Evidence, sql = s.CreateIndexSql
                }),
                candidates = result.Candidates.Select(c => new
                {
                    strategy = c.Candidate.Strategy,
                    status = c.Outcome.Status.ToString(),
                    sql = c.Candidate.Sql
                }),
                chosen = result.Chosen?.Candidate.Strategy,
                chosenSql = result.Chosen?.Candidate.Sql,
                cost = result.Cost is { } cost
                    ? new { method = cost.Method, costs = cost.Costs.Select(c => new { strategy = c.Strategy, cost = c.Cost }) }
                    : null
            };

            return JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                WriteIndented = true,
                // Bez ovoga bi "č" i "'" izašli kao \u010D i \u0027. Izveštaj ne ide u HTML, pa je ovo bezbedno.
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                // Cena može biti beskonačna (prekinut kandidat), a JSON nema zapis za beskonačno.
                NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
            });
        }
    }
}

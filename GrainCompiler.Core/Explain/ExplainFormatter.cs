using System.Text;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;

namespace GrainCompiler.Core.Explain
{
    /// <summary>
    /// Pretvara CompileResult u tekst za čoveka. Ništa ne zaključuje sam: svaka rečenica dolazi iz nekog
    /// polja rezultata (presuda, koraka dokaza, kontraprimera, provere), pa je objašnjenje izvedeno iz
    /// stvarne derivacije, a ne napisano naknadno (§11 specifikacije).
    /// </summary>
    public static class ExplainFormatter
    {
        public static string Format(CompileResult result)
        {
            var text = new StringBuilder();

            text.AppendLine("UPIT");
            text.AppendLine(Indent(result.Sql.Trim(), 2));
            text.AppendLine();
            text.AppendLine("ISHOD: " + StatusText(result));

            if (result.Error is not null)
            {
                text.AppendLine("  " + result.Error);
                return text.ToString().TrimEnd();
            }

            text.AppendLine();
            text.AppendLine("PRESUDE");
            for (var i = 0; i < result.Verdicts.Count; i++)
                AppendVerdict(text, i + 1, result.Verdicts[i]);

            if (result.OriginalCheck?.Counterexample is { } example)
            {
                text.AppendLine();
                text.AppendLine("KONTRAPRIMER ZA ORIGINALNI UPIT");
                text.AppendLine("  Na ovoj bazi:");
                text.AppendLine(Indent(example.Data, 4));
                text.AppendLine($"  tačan rezultat: {example.Expected}");
                text.AppendLine($"  upit vraća:     {example.Actual}");
            }

            if (result.Candidates.Count > 0 || result.NotApplicable.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("KANDIDATI ZA POPRAVKU");
                foreach (var check in result.Candidates)
                {
                    text.AppendLine($"  - {check.Candidate.Strategy}: {OutcomeText(check.Outcome)}");
                    text.AppendLine($"    {check.Candidate.Description}");
                }
                foreach (var skipped in result.NotApplicable)
                    text.AppendLine($"  - {skipped.Strategy}: nije primenljivo ({skipped.NotApplicableReason})");
            }

            if (result.Chosen is { } chosen)
            {
                text.AppendLine();
                text.AppendLine($"IZABRANA POPRAVKA: {chosen.Candidate.Strategy}");
                text.AppendLine(Indent(chosen.Candidate.Sql, 2));
            }

            text.AppendLine();
            text.AppendLine("GRANICA GARANCIJE");
            text.AppendLine("  - Presuda \"bezbedno\" važi za svaku bazu koja poštuje deklarisane PRIMARY KEY, UNIQUE i NOT NULL.");
            text.AppendLine("  - Strani ključevi se ne koriste; podržan je samo INNER JOIN.");
            text.AppendLine("  - Ne proverava se gubitak redova (red bez para u INNER JOIN-u nestaje iz rezultata).");
            text.AppendLine("  - Alat dokazuje umnožavanje redova, ne nameru autora upita.");
            if (result.DatabasesPerCheck > 0)
                text.AppendLine($"  - Popravke su proverene na {result.DatabasesPerCheck} nasumičnih baza: to je testiranje, ne dokaz.");

            return text.ToString().TrimEnd();
        }

        private static void AppendVerdict(StringBuilder text, int number, AggregateVerdict verdict)
        {
            var name = SqlWriter.Aggregate(verdict.Aggregate);
            var kind = verdict.Kind switch
            {
                VerdictKind.Safe => "BEZBEDNO",
                VerdictKind.FanOut => "FAN-OUT",
                _ => "NEPOZNATO"
            };
            text.AppendLine($"  [{number}] {name}: {kind}");

            if (verdict.Proof is { } proof)
            {
                text.AppendLine($"      Fiksiran je jedan red tabele {proof.MeasureAlias} (mera) i jedna grupa.");
                foreach (var step in verdict.Steps)
                {
                    text.AppendLine($"      {step.Alias} je određena ključem {{{string.Join(", ", step.Key.Columns)}}}:");
                    foreach (var reason in step.Because)
                        text.AppendLine($"         {reason}");
                }
                foreach (var alias in verdict.MultipliedBy)
                {
                    var table = proof.Facts.Tables[alias];
                    var keys = string.Join(" ili ", table.Keys.Select(k => "{" + string.Join(", ", k.Columns) + "}"));
                    var known = proof.KnownColumns(alias);
                    text.AppendLine($"      {alias} NIJE određena: ključ {(keys.Length == 0 ? "ne postoji" : keys)}, " +
                                    $"a poznato je samo: {(known.Count == 0 ? "ništa" : string.Join(", ", known))}");
                }
            }

            foreach (var step in verdict.Assumptions)
                text.AppendLine($"      PRETPOSTAVKA [{step.Key.Evidence}]: {{{string.Join(", ", step.Key.Columns)}}} je jedinstveno u {step.Alias}");
            text.AppendLine($"      Zaključak: {verdict.Explanation}");
        }

        private static string StatusText(CompileResult result) => result.Status switch
        {
            CompileStatus.Safe => "svi agregati su bezbedni",
            CompileStatus.Hazard when result.Chosen is not null => "nađen fan-out; postoji proverena popravka",
            CompileStatus.Hazard => "nađen fan-out; nijedna popravka nije prošla proveru",
            CompileStatus.Unknown => "za neki agregat ne može da se odredi mera",
            CompileStatus.Unsupported => "upit je van podržanog fragmenta",
            _ => "upit nije ispravan za ovu bazu"
        };

        private static string OutcomeText(VerificationOutcome outcome) => outcome.Status switch
        {
            VerificationStatus.Pass => $"PROVERENO ({outcome.DatabasesChecked} baza, bez razlike)",
            VerificationStatus.Counterexample => $"PALO na bazi #{outcome.DatabasesChecked}: " +
                $"tačno {outcome.Counterexample!.Expected}, kandidat {outcome.Counterexample.Actual}",
            _ => $"GREŠKA: {outcome.Error}"
        };

        private static string Indent(string text, int spaces) =>
            string.Join("\n", text.Split('\n').Select(line => new string(' ', spaces) + line.TrimEnd('\r')));
    }
}

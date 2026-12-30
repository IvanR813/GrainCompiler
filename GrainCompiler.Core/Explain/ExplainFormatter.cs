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

            // "glavni upit" ovde znači pomoćni blok sa grupama koji je napravio BlockShaper; korisnik ga nije napisao.
            var intermediate = result.Blocks.Where(b => b.Output is not null && b.Source.Label != "glavni upit").ToList();
            if (intermediate.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("MEĐUREZULTATI (blokovi pre glavnog upita)");
                foreach (var block in intermediate)
                {
                    text.AppendLine($"  {block.Source.Label}: {KeysText(block.Output!)}");
                }
            }

            text.AppendLine();
            text.AppendLine("PRESUDE");
            for (var i = 0; i < result.Verdicts.Count; i++)
                AppendVerdict(text, i + 1, result.Verdicts[i], showBlock: intermediate.Count > 0);

            if (result.OriginalCheck?.Counterexample is { } example)
            {
                text.AppendLine();
                text.AppendLine("KONTRAPRIMER ZA ORIGINALNI UPIT");
                text.AppendLine("  Na ovoj bazi:");
                text.AppendLine(Indent(example.Data, 4));
                text.AppendLine($"  tačan rezultat: {example.Expected}");
                text.AppendLine($"  upit vraća:     {example.Actual}");
            }

            else if (result.OriginalCheck?.Status == VerificationStatus.Pass)
            {
                text.AppendLine();
                text.AppendLine("KONTRAPRIMER NIJE NAĐEN");
                text.AppendLine($"  Šema dozvoljava fan-out, ali se na {result.DatabasesPerCheck} baza rezultat nije razlikovao.");
                text.AppendLine("  Moguće je da uslovi upita protivreče jedan drugom, ili da ga sprečava nešto što alat ne vidi.");
            }

            if (result.KeySuggestions.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("DA LI U ŠEMI SAMO NEDOSTAJE KLJUČ?");
                foreach (var s in result.KeySuggestions)
                {
                    text.AppendLine($"  - {s.Table} {{{string.Join(", ", s.Columns)}}}: " + s.Support switch
                    {
                        KeySupport.Holds => $"verovatno da ({s.Evidence}). Ako to uvek važi, zapiši ga i fan-out nestaje:",
                        KeySupport.Contradicted => $"ne, umnožavanje je stvarno ({s.Evidence})",
                        KeySupport.TooFewRows => $"ne može se reći iz podataka ({s.Evidence})",
                        _ => s.Evidence
                    });
                    if (s.CreateIndexSql is { } create) text.AppendLine($"      {create}");
                }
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
                if (result.Cost is { } cost)
                {
                    var prices = cost.Costs.Select(c => $"{c.Strategy} {c.Cost:0.##}");
                    text.AppendLine($"  Izabrana po ceni ({cost.Method}): {string.Join("; ", prices)}");
                }
                text.AppendLine(Indent(chosen.Candidate.Sql, 2));
            }

            if (result.LossNotes.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("NAPOMENA: REDOVI BEZ PARA U INNER JOIN-U");
                foreach (var note in result.LossNotes)
                {
                    var because = string.Join(", ", note.Because);
                    text.AppendLine(note.Lost > 0
                        ? $"  - {note.Table}: {note.Lost} od {note.Total} redova nije u rezultatu, jer nema para u: {because}  (npr. {note.Example})"
                        : $"  - {note.Table}: za sada nijedan red ne nestaje, ali ništa ne garantuje par u: {because}");
                }
                text.AppendLine("  Ako ti redovi treba da ostanu, upotrebi LEFT JOIN. Ako je izbacivanje namerno, sve je u redu.");
            }

            text.AppendLine();
            text.AppendLine("GRANICA GARANCIJE");
            text.AppendLine("  - Presuda \"bezbedno\" važi za svaku bazu koja poštuje deklarisane PRIMARY KEY, UNIQUE i NOT NULL.");
            if (result.Verdicts.Any(v => v.Assumptions.Any()))
                text.AppendLine("  - Neke presude zavise od navedenih PRETPOSTAVKI. Baza ih ne garantuje: novi red može da ih obori.");
            text.AppendLine("  - Strani ključevi se ne koriste u dokazu fan-out-a, samo za napomenu o redovima bez para.");
            text.AppendLine("  - Redovi bez para se samo prijavljuju; alat ne zna da li je njihovo izbacivanje namerno.");
            text.AppendLine("  - Alat dokazuje umnožavanje redova, ne nameru autora upita.");
            if (result.DatabasesPerCheck > 0)
                text.AppendLine($"  - Popravke su proverene na {result.DatabasesPerCheck} nasumičnih baza: to je testiranje, ne dokaz.");

            return text.ToString().TrimEnd();
        }

        private static void AppendVerdict(StringBuilder text, int number, AggregateVerdict verdict, bool showBlock)
        {
            var name = SqlWriter.Aggregate(verdict.Aggregate);
            var kind = verdict.Kind switch
            {
                VerdictKind.Safe => "BEZBEDNO",
                VerdictKind.FanOut => "FAN-OUT",
                _ => "NEPOZNATO"
            };
            text.AppendLine($"  [{number}] {name}: {kind}{(showBlock ? $"   ({verdict.Block})" : "")}");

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
                    // Zbunjujući slučaj: ceo ključ JESTE poznat, ali njegova kolona može biti NULL.
                    if (table.Keys.Any(k => k.Usable && k.Columns.All(c => known.Contains(c, StringComparer.OrdinalIgnoreCase))))
                        text.AppendLine($"         Ključ je poznat, ali može biti NULL, a SQLite dozvoljava više redova sa NULL (i za PRIMARY KEY koji nije INTEGER). Dodaj NOT NULL.");
                }
            }

            foreach (var step in verdict.Assumptions)
                text.AppendLine($"      PRETPOSTAVKA [{step.Key.Evidence}]: {{{string.Join(", ", step.Key.Columns)}}} je jedinstveno u {step.Alias}");
            text.AppendLine($"      Zaključak: {verdict.Explanation}");
        }

        private static string KeysText(TableInfo output)
        {
            if (output.Keys.Count == 0) return "nema ključ (isti red može da se ponovi)";
            if (output.Keys.Any(k => k.Columns.Count == 0)) return "najviše jedan red";
            return "ključ " + string.Join(" ili ", output.Keys.Select(k => "{" + string.Join(", ", k.Columns) + "}"));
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

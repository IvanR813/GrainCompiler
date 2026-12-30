using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using GrainCompiler.Core.Codegen;
using GrainCompiler.Core.Pipeline;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Core.Verify;
using Microsoft.Data.Sqlite;

// Pušta alat na ceo skup upita i pravi CSV sa jednim redom po upitu, pa zbirni pregled na ekranu.
//
//   dotnet run --project GrainCompiler.Bench -- <upiti.json> <folder sa bazama> [--dbs 40] [--out rezultati.csv] [--limit N]
//
// upiti.json: lista objekata sa poljima "db_id" i "query" (Spider) ili "SQL" (BIRD). Ako postoji i polje
// "expected" ("safe" ili "fanout"), računa se i tačnost.
// Baza se traži kao <folder>/<db_id>/<db_id>.sqlite ili <folder>/<db_id>.sqlite.

if (args.Length < 2)
{
    Console.Error.WriteLine("Upotreba: <upiti.json> <folder sa bazama> [--dbs 40] [--out rezultati.csv] [--limit N]");
    return 4;
}

string Option(string name, string fallback)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : fallback;
}

var databases = int.Parse(Option("--dbs", "40"), CultureInfo.InvariantCulture);
var limit = int.Parse(Option("--limit", int.MaxValue.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
var output = Option("--out", "rezultati.csv");

var pipeline = new GrainCompilerPipeline(new PipelineOptions { Databases = databases, ReportLostRows = false });
var rows = new List<Row>();

using (var json = JsonDocument.Parse(File.ReadAllText(args[0])))
{
    var index = 0;
    foreach (var item in json.RootElement.EnumerateArray().Take(limit))
    {
        var database = item.GetProperty("db_id").GetString()!;
        var sql = (item.TryGetProperty("query", out var q) ? q : item.GetProperty("SQL")).GetString()!.Trim().TrimEnd(';');
        var expected = item.TryGetProperty("expected", out var e) ? e.GetString() : null;
        rows.Add(Measure(index++, database, sql, expected));
        if (index % 200 == 0) Console.Error.WriteLine($"  {index} upita...");
    }
}

WriteCsv(output, rows);
Summary(rows);
Console.WriteLine($"\nDetalji: {output}");
return 0;

Row Measure(int index, string database, string sql, string? expected)
{
    var path = new[] { Path.Combine(args[1], database, database + ".sqlite"), Path.Combine(args[1], database + ".sqlite") }
        .FirstOrDefault(File.Exists);
    if (path is null) return new Row(index, database, "NoDatabase", "", "", expected, 0, sql);

    var watch = Stopwatch.StartNew();
    try
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        var result = pipeline.Compile(db, sql);

        var why = result.Error ?? string.Join("; ", result.Verdicts.Where(v => v.Kind != VerdictKind.Safe)
            .Select(v => $"{SqlWriter.Aggregate(v.Aggregate)}: {v.Explanation}"));
        var check = result.Status != CompileStatus.Hazard ? ""
            : (result.OriginalCheck!.Status == VerificationStatus.Counterexample ? "potvrdjeno" : "nepotvrdjeno")
              + (result.Chosen is null ? ", bez popravke" : ", popravljeno");
        var status = result.Status == CompileStatus.Safe && result.Verdicts.Count == 0 ? "NoAggregate" : result.Status.ToString();
        return new Row(index, database, status, check, why, expected, watch.ElapsedMilliseconds, sql);
    }
    catch (Exception exception)
    {
        // Pad alata na jednom upitu ne sme da prekine merenje, ali mora da se vidi: to je greška u alatu.
        return new Row(index, database, "Crash", "", $"{exception.GetType().Name}: {exception.Message}", expected, watch.ElapsedMilliseconds, sql);
    }
}

static void WriteCsv(string path, List<Row> rows)
{
    static string Cell(object? value) => "\"" + (value?.ToString() ?? "").Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";

    var csv = new StringBuilder("index,db_id,status,check,why,expected,ms,sql\n");
    foreach (var r in rows)
        csv.AppendJoin(',', new object?[] { r.Index, r.Database, r.Status, r.Check, r.Why, r.Expected, r.Milliseconds, r.Sql }.Select(Cell)).Append('\n');
    File.WriteAllText(path, csv.ToString(), new UTF8Encoding(false));
}

static void Summary(List<Row> rows)
{
    Console.WriteLine($"Upita: {rows.Count}");
    foreach (var group in rows.GroupBy(r => r.Status).OrderByDescending(g => g.Count()))
        Console.WriteLine($"  {group.Key,-12} {group.Count(),6}  ({100.0 * group.Count() / rows.Count:0.0}%)");

    var hazards = rows.Where(r => r.Status == nameof(CompileStatus.Hazard)).ToList();
    if (hazards.Count > 0)
        Console.WriteLine($"Fan-out: {hazards.Count}, potvrđeno kontraprimerom {hazards.Count(r => r.Check.StartsWith("potvrdjeno"))}, " +
                          $"sa proverenom popravkom {hazards.Count(r => r.Check.EndsWith("popravljeno"))}");

    // Najčešći razlozi odbijanja: spisak posla za sledeće proširenje, poređan po koristi.
    var reasons = rows.Where(r => r.Status is nameof(CompileStatus.Unsupported) or nameof(CompileStatus.Invalid) or "Crash")
        .GroupBy(r => r.Status + ": " + Shorten(r.Why)).OrderByDescending(g => g.Count()).Take(12).ToList();
    if (reasons.Count > 0) Console.WriteLine("Najčešći razlozi odbijanja:");
    foreach (var reason in reasons) Console.WriteLine($"  {reason.Count(),6}  {reason.Key}");

    var labeled = rows.Where(r => r.Expected is not null).ToList();
    if (labeled.Count == 0) return;
    int Count(string expected, string status) => labeled.Count(r => r.Expected == expected && r.Status == status);
    Console.WriteLine("Prema poznatom odgovoru:");
    Console.WriteLine($"  stvaran fan-out: nađen {Count("fanout", "Hazard")}, propušten {Count("fanout", "Safe")}, od {labeled.Count(r => r.Expected == "fanout")}");
    Console.WriteLine($"  bezbedan upit:   priznat {Count("safe", "Safe")}, lažna uzbuna {Count("safe", "Hazard")}, od {labeled.Count(r => r.Expected == "safe")}");
}

/// Razlog bez konkretnih imena, da bi se isti razlozi sabrali: "Podupit u WHERE/ON uslovu nije podržan: x IN (...)" → deo pre ":".
static string Shorten(string reason)
{
    var cut = reason.IndexOf(": ", StringComparison.Ordinal);
    var text = cut > 0 ? reason[..cut] : reason;
    text = System.Text.RegularExpressions.Regex.Replace(text, "'[^']*'", "'...'");
    return text.Length > 110 ? text[..110] + "..." : text;
}

internal sealed record Row(int Index, string Database, string Status, string Check, string Why, string? Expected, long Milliseconds, string Sql);

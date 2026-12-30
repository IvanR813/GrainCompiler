using GrainCompiler.Web;

// Pokretanje: dotnet run --project GrainCompiler.Web
var builder = WebApplication.CreateBuilder(args);

// Bez podešavanja sluša samo na ovom računaru.
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://localhost:5080");

var app = builder.Build();

app.UseDefaultFiles();   // "/" vraća wwwroot/index.html
app.UseStaticFiles();

app.MapGet("/api/primeri", () => new { sema = Primeri.Sema, upiti = Primeri.Upiti });
app.MapPost("/api/analiza", (Zahtev zahtev) => Analiza.Pokreni(zahtev.Sema ?? "", zahtev.Sql ?? "", zahtev.TraziKljuceve));

app.Run();

public sealed record Zahtev(string? Sema, string? Sql, bool TraziKljuceve = false);

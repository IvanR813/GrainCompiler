using GrainCompiler.Web;

// Pokretanje: dotnet run --project GrainCompiler.Web
var builder = WebApplication.CreateBuilder(args);

// Bez podešavanja sluša samo na ovom računaru.
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://localhost:5080");

var app = builder.Build();

app.UseDefaultFiles();   // "/" vraća wwwroot/index.html
// Pregledač pre svake upotrebe pita da li se fajl promenio. Bez ovoga posle izmene može da spoji nov HTML sa starim CSS-om.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = o => o.Context.Response.Headers.CacheControl = "no-cache"
});

app.MapGet("/api/primeri", () => new { sema = Primeri.Sema, podaci = Primeri.Podaci, upiti = Primeri.Upiti });
app.MapPost("/api/analiza", (Zahtev zahtev) => Analiza.Pokreni(zahtev.Sema ?? "", zahtev.Podaci ?? "", zahtev.Sql ?? "", zahtev.TraziKljuceve));
app.MapPost("/api/baza", (Zahtev zahtev) => Baza.Napravi(zahtev.Sema ?? "", zahtev.Podaci ?? ""));

app.Run();

public sealed record Zahtev(string? Sema, string? Podaci, string? Sql, bool TraziKljuceve = false);

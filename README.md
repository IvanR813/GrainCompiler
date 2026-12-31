# GrainCompiler

Alat koji čita SQL upit i proverava da li JOIN umnožava redove koje agregat sabira. Ako umnožava, pokazuje podatke na kojima se greška vidi i predlaže proveren ispravljen upit.

```sql
SELECT c.id, SUM(o.amount), SUM(p.amount)
FROM customer c
JOIN orders o ON o.customer_id = c.id
JOIN payments p ON p.customer_id = c.id
GROUP BY c.id
```

Ana ima dve porudžbine (100 i 200) i tri uplate. Upit je ispravan SQL, ali vraća 900 umesto 300, jer se svaka porudžbina ponovi za svaku uplatu. GrainCompiler to zaključuje iz ključeva i uslova u upitu, pre nego što se upit izvrši.

## Pokretanje

Potreban je .NET 10 SDK.

```bash
git clone https://github.com/IvanR813/GrainCompiler
cd GrainCompiler
dotnet run --project GrainCompiler.Web                          # web demo, http://localhost:5080
dotnet run --project GrainCompiler.Cli                          # ugrađeni primer
dotnet run --project GrainCompiler.Cli -- sema.sql upit.sql     # sopstvena šema i upit
dotnet run --project GrainCompiler.Cli -- baza.db upit.sql      # postojeća SQLite baza, samo čitanje
dotnet test
```

Korisne opcije: `--mode explain|repair|reject`, `--json`, `--discover-keys`, `--key "tabela: kolona"`, `--cost`.

## Kako radi

1. `SqlFrontend` parsira upit, a `QueryAnalyzer` ga deli na blokove (WITH delovi, podupiti, glavni upit).
2. `HazardDetector` za svaki agregat pita: ako znam jedan red mere i jednu grupu, da li je svaka druga tabela određena preko nekog svog ključa? Tabela koja nije određena može da ponovi red mere.
3. `Verifier` na nasumičnim bazama traži kontraprimer za originalni upit i proverava svaku predloženu popravku.
4. `LossAnalyzer` i `KeyAdvisor` dodaju napomene o izgubljenim redovima i ključevima koji možda nedostaju.

| Projekat | Uloga |
|---|---|
| `GrainCompiler.Core` | katalog, parser, analiza, popravke i provera |
| `GrainCompiler.Cli` | komandna linija |
| `GrainCompiler.Web` | web demo |
| `GrainCompiler.Bench` | merenje na skupovima upita |
| `GrainCompiler.Tests` | testovi |

## Šta je podržano

- **Radi:** `INNER` i `LEFT JOIN ... ON`, `WITH`, podupiti u `FROM` delu, `WHERE`, `GROUP BY` po kolonama, `HAVING`, `ORDER BY`, `LIMIT`, `SUM`, `COUNT`, `AVG`, `MIN`, `MAX` i izrazi nad njima.
- **Još ne radi:** podupiti u `WHERE` delu, `UNION`, rekurzivni `WITH`, `GROUP BY` po izrazu, prozorske funkcije, `USING`, tabele odvojene zarezom.

Upit van ovog dela se odbija uz razlog i nikad se ne proglašava bezbednim.

Presuda "bezbedno" je dokaz koji važi dok baza poštuje ključeve iz šeme. Popravke su testirane na nasumičnim bazama, što nije dokaz.

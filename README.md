# GrainCompiler

Alat koji čita SQL upit i proverava da li JOIN umnožava redove koje `SUM` sabira.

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
dotnet run --project GrainCompiler.Web    # web demo, http://localhost:5080
dotnet run --project GrainCompiler.Cli    # isti primer u terminalu
dotnet test
```

## Kako radi

1. `SchemaCatalog` čita tabele, ključeve i strane ključeve iz SQLite baze.
2. `SqlFrontend` parsira upit, a `RelNodeBuilder` od njega pravi plan.
3. `HazardDetector` za svaki agregat pita: ako znam jedan red mere i jednu grupu, da li je svaka druga tabela određena preko nekog svog ključa? Tabela koja nije određena može da ponovi red mere.

| Projekat | Uloga |
|---|---|
| `GrainCompiler.Core` | katalog, parser, plan i analiza |
| `GrainCompiler.Cli` | primer u terminalu |
| `GrainCompiler.Web` | web demo, bez dodatnih paketa |
| `GrainCompiler.Tests` | testovi |

Web demo uz presudu pokazuje i zbir u kom je svaki red mere uračunat jednom. Tako se zaključak vidi i na podacima.

## Šta je podržano

- **Radi:** jedan `SELECT`, `INNER JOIN ... ON`, `WHERE`, `GROUP BY` po kolonama, `SUM(kolona)`, `AS`.
- **Još ne radi:** `LEFT JOIN`, `COUNT`, `AVG`, `HAVING`, `ORDER BY`, `LIMIT`, `DISTINCT`, `WITH`, `UNION`, podupiti, prozorske funkcije.

Upit van ovog dela se odbija uz razlog i nikad se ne proglašava bezbednim.

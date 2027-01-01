# GrainCompiler
[![DOI](https://zenodo.org/badge/DOI/10.5281/zenodo.25854089.svg)](https://doi.org/10.5281/zenodo.25854089)

GrainCompiler čita SQL upit i proverava da li `JOIN` umnožava redove koje agregat sabira. Ako umnožava, pokazuje podatke na kojima se greška vidi i predlaže ispravljen upit.

> **Eksperimentalna verzija.** Ova grana sadrži sve do sada dodate funkcije, koje se još proveravaju. Na grani `main` ih prolazim i prenosim deo po deo.

> **In English:** GrainCompiler is a static analyzer for SQL aggregates that are silently wrong. It uses keys and join conditions to decide whether a `JOIN` can repeat the rows an aggregate adds up (fan-out), shows a small database where the error is visible, and suggests a tested rewrite. The interface and messages are in Serbian. To try it, follow the commands under "Brzi početak".

## Problem

```sql
SELECT c.id, SUM(o.amount), SUM(p.amount)
FROM customer c
JOIN orders o ON o.customer_id = c.id
JOIN payments p ON p.customer_id = c.id
GROUP BY c.id
```

Ana ima dve porudžbine (100 i 200) i tri uplate (10, 20 i 30).

| | Upit vraća | Tačno je |
|---|---|---|
| Zbir porudžbina | 900 | 300 |
| Zbir uplata | 120 | 60 |

Svaka porudžbina se ponovi za svaku uplatu, i obrnuto. Baza ne prijavljuje grešku, jer je upit ispravan SQL.

Ovo nije optimizator upita. Optimizator isti rezultat računa brže, a GrainCompiler proverava da li se u njemu neki red broji više puta.

## Brzi početak

Potrebni su [Git](https://git-scm.com) i [.NET 10 SDK](https://dotnet.microsoft.com/download). Baza se ne instalira posebno.

```bash
git clone -b v1-integracija https://github.com/IvanR813/GrainCompiler.git
cd GrainCompiler
dotnet run --project GrainCompiler.Web
```

Otvori http://localhost:5080, izaberi primer i pokreni analizu. Možeš da uneseš i svoje tabele, podatke i upit. Program se zaustavlja sa `Ctrl + C`.

## Komandna linija

```bash
dotnet run --project GrainCompiler.Cli                         # ugrađeni primer
dotnet run --project GrainCompiler.Cli -- sema.sql upit.sql    # šema i upit iz fajlova
dotnet run --project GrainCompiler.Cli -- baza.db upit.sql     # tvoja SQLite baza, samo čitanje
dotnet run --project GrainCompiler.Cli -- sema.sql -e "SELECT SUM(amount) FROM orders"
```

| Opcija | Značenje |
|---|---|
| `--mode explain` | objasni presudu (podrazumevano) |
| `--mode repair` | na standardni izlaz ispiši samo ispravljen upit |
| `--mode reject` | odbij upit koji nije bezbedan |
| `--json` | izveštaj kao JSON |
| `--key "tabela: kolona"` | navedi ključ koji nije u šemi |
| `--discover-keys` | traži ključeve i u podacima |
| `--cost` | među proverenim popravkama izaberi najjeftiniju |

Izlazni kod: `0` u redu, `1` nađen problem, `2` odbijeno, `3` nepodržano, `4` neispravan upit ili poziv.

## Kako radi

1. `SqlFrontend` parsira upit, a `QueryAnalyzer` ga deli na blokove (delovi iz `WITH`, podupiti, glavni upit).
2. `HazardDetector` za svaki agregat pita: ako znam jedan red koji se sabira i jednu grupu, da li je svaka druga tabela određena preko nekog svog ključa? Tabela koja nije određena može da ponovi taj red.
3. `Verifier` na nasumičnim bazama traži primer na kom originalni upit greši i proverava svaku predloženu popravku.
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
- **Još ne radi:** podupiti u `WHERE` delu, `UNION`, rekurzivni `WITH`, `GROUP BY` po izrazu, prozorske funkcije (`OVER`), `USING`, tabele odvojene zarezom.

Nepodržan upit se odbija uz razlog i nikad se ne proglašava bezbednim.

## Šta presuda znači

- **Bezbedno** važi za svaku bazu koja poštuje ključeve i `NOT NULL` iz šeme.
- **Popravke** su proverene na nasumičnim bazama. To je testiranje, a ne dokaz.
- **`AVG`** ponekad daje lažnu uzbunu: ako se svaki red ponovi isti broj puta, prosek ostaje tačan, a alat to još ne prepoznaje.
- **Brojanje preko `SUM(CASE WHEN ... THEN 1 ELSE 0 END)`** po koloni nadređene tabele takođe može da bude lažna uzbuna: alat to tumači kao vrednost nadređene tabele, a namera je često da se prebroje spojeni redovi.

## Testovi i merenje

```bash
dotnet test
dotnet run --project GrainCompiler.Bench -- skup-upita/osnovni.json skup-upita/baze
```

| Skup u folderu `skup-upita` | Upita | Propuštene greške | Lažne uzbune |
|---|---|---|---|
| `osnovni.json` | 1.292 | 0 | 0 |
| `with-i-podupiti.json` | 2.736 | 0 | 0 |
| `tezi.json` | 1.500 | 0 | 0 |
| `ostali-agregati.json` | 2.460 | 0 | 24, sve kod `AVG` |

Upiti su računarski napravljeni nad malim šemama. Rezultat zato pokazuje ponašanje na ovim oblicima, a ne koliko su greške česte u praksi.

## Srodni radovi

- [Grain-Aware Data Transformations](https://arxiv.org/abs/2601.00995), 2026: formalna definicija grain-a i pravila za njegovo izvođenje.
- [sqlsure](https://github.com/sqlsure/sqlsure): alat u Pythonu koji proverava SQL prema deklarisanim činjenicama o šemi.

## Licenca i autor

Kod je pod licencom MIT (`LICENSE`). Fontovi IBM Plex imaju svoju licencu, u `GrainCompiler.Web/wwwroot/fontovi/LICENSE.txt`.

Ivan Radoš, Fakultet organizacionih nauka, Univerzitet u Beogradu

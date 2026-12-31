const $ = (id) => document.getElementById(id);

// Pravi element sa tekstom ili decom. Tekst ide kroz append, pa SQL ne može da postane HTML.
function el(tag, klasa, ...deca) {
  const e = document.createElement(tag);
  if (klasa) e.className = klasa;
  e.append(...deca.flat().filter((d) => d !== null && d !== undefined && d !== false).map((d) => (d instanceof Node ? d : String(d))));
  return e;
}

const prikazVrednosti = (v) => (v === null || v === undefined ? "NULL" : typeof v === "number" ? Number(v.toFixed(4)) : v);

const STANJE = {
  FanOut: { znak: "×", kratko: "umnoženo", puno: "× Redovi se umnožavaju" },
  Safe: { znak: "=", kratko: "ispravno", puno: "= Svaki red ulazi jednom" },
  Unknown: { znak: "?", kratko: "ne može da se utvrdi", puno: "? Ne može da se utvrdi" },
};

let primeri = [];
let odgovor = null;      // poslednji uspešan odgovor servera
let analizirano = "";    // upit na koji se odgovor odnosi
let izabrani = 0;        // redni broj agregata koji se prikazuje
let zahtev = 0;          // da zakasneli odgovor ne pregazi noviji
let primer = { sema: "", podaci: "" };   // zajednička baza svih primera
let deo = "sql";         // otvoreno polje: "sema", "podaci" ili "sql"

const POLJA = ["sema", "podaci", "sql"];

// ---------------------------------------------------------------- editor

// \b ne zna za naša slova, pa bi u "Đorđe" našao reč "or". Zato se granica reči proverava ručno.
const KLJUCNE = /(?<![\p{L}\p{N}_])(SELECT|FROM|INNER|LEFT|OUTER|JOIN|ON|WHERE|GROUP|BY|HAVING|ORDER|LIMIT|OFFSET|AS|AND|OR|NOT|NULL|IN|WITH|UNION|DISTINCT|CASE|WHEN|THEN|ELSE|END|DESC|ASC|CREATE|TABLE|PRIMARY|FOREIGN|KEY|REFERENCES|UNIQUE|INSERT|INTO|VALUES|UPDATE|SET|DELETE)(?![\p{L}\p{N}_])/giu;

function obojen(tekst) {
  const delovi = [];
  let od = 0;
  for (const m of tekst.matchAll(KLJUCNE)) {
    delovi.push(tekst.slice(od, m.index), el("b", "", m[0]));
    od = m.index + m[0].length;
  }
  delovi.push(tekst.slice(od));
  return delovi;
}

const nacrtajUpit = (oznake, klasa) => nacrtaj("sql", oznake, klasa);

function nacrtaj(polje, oznake = [], klasa = "") {
  const sql = $(polje).value;
  const delovi = [];
  let od = 0;
  for (const o of [...oznake].sort((a, b) => a.od - b.od)) {
    if (o.od < od) continue;
    delovi.push(...obojen(sql.slice(od, o.od)), el("mark", klasa, obojen(sql.slice(o.od, o.do))));
    od = o.do;
  }
  delovi.push(...obojen(sql.slice(od)), "\n");
  $(`odraz-${polje}`).replaceChildren(...delovi);
}

function napomenaUzUpit(tekst, neutralno = false) {
  $("oznaka").textContent = tekst;
  $("oznaka").className = neutralno ? "neutralno" : "";
}

// Parser javlja "Line: 2, Col: 14"; pretvara se u jedan označen deo teksta.
function mestoGreske(poruka) {
  const m = /Line: (\d+), Col: (\d+)/.exec(poruka);
  if (!m) return null;
  const sql = $("sql").value;
  const pocetakReda = sql.split("\n").slice(0, m[1] - 1).reduce((zbir, red) => zbir + red.length + 1, 0);
  const od = Math.min(pocetakReda + Number(m[2]) - 1, Math.max(0, sql.length - 1));
  const rec = /^[\p{L}\p{N}_]+/u.exec(sql.slice(od));
  return { red: m[1], raspon: { od, do: od + (rec ? rec[0].length : 1) } };
}

// ---------------------------------------------------------------- delovi rezultata

function tabela(kolone, redovi) {
  const brojevna = kolone.map((_, i) => redovi.some((r) => typeof r[i] === "number"));
  return el("div", "klizac", el("table", "",
    el("thead", "", el("tr", "", kolone.map((k, i) => el("th", brojevna[i] ? "broj" : "", k)))),
    el("tbody", "", redovi.map((r) => el("tr", "", r.map((v, i) => el("td", brojevna[i] ? "broj" : "", prikazVrednosti(v))))))));
}

const detalji = (naslov, ...sadrzaj) => el("details", "", el("summary", "", naslov), ...sadrzaj);
const puta = (n) => (n % 10 === 1 && n % 100 !== 11 ? `${n} put` : `${n} puta`);

function doprinos(p, vrednost) {
  if (vrednost === null) return "NULL, ne računa se";
  return p.funkcija === "COUNT" ? "+1" : p.funkcija === "SUM" ? `+${prikazVrednosti(vrednost)}` : prikazVrednosti(vrednost);
}

function trag(p) {
  const t = p.trag;
  const jednaTabela = !t.izvor.includes(" × ");
  const uZagradi = p.agregat.slice(p.agregat.indexOf("(") + 1, -1);
  const argument = uZagradi.length <= 16 ? uZagradi : "vrednost";
  const kutija = el("div", "trag", el("div", "zaglavlje",
    el("span", "", `Red iz ${t.izvor}`), el("span", ""),
    el("span", "", el("span", "", `Posle spoja sa ${t.spojeno}`), el("span", "", `Ulazi u ${p.funkcija}`))));

  for (const r of t.redovi) {
    const ponavljanje = r.pojave.some((x) => x.ponovljeno);
    kutija.append(el("div", ponavljanje ? "izvor ima-ponavljanja" : "izvor",
      el("div", "polazni", jednaTabela ? `${t.izvor} ${r.opis}` : r.opis, el("b", "", `${argument} = ${prikazVrednosti(r.vrednost)}`)),
      el("div", "stub"),
      el("ol", "pojave", r.pojave.map((x, i) => {
        const red = el("li", x.ponovljeno ? "ponovljeno" : "",
          el("span", "", x.opis || "isti red"),
          el("span", "doprinos", doprinos(p, r.vrednost), x.ponovljeno && el("small", "", " ponovljeno")));
        red.style.setProperty("--red", i);
        return red;
      }), r.josPojava > 0 && el("li", "jos", el("span", "", `i još ${puta(r.josPojava)}`)))));
  }
  const jos = t.josRedova > 0 && el("p", "tiho", `Prikazano je prvih ${t.redovi.length} redova. Ima ih još ${t.josRedova}.`);
  return [kutija, jos];
}

function grupe(p) {
  const t = p.trag;
  const imaRazlike = t.grupe.some((g) => g.razlika);
  const redovi = t.grupe.map((g) => el("tr", "", el("td", "", g.naziv),
    el("td", g.razlika ? "broj pogresno" : "broj", prikazVrednosti(g.upit)),
    imaRazlike && el("td", "broj", prikazVrednosti(g.tacno))));
  return [
    el("h3", "", imaRazlike ? "Zbog toga je rezultat pogrešan" : "Rezultat po grupama"),
    el("div", "klizac", el("table", "",
      el("thead", "", el("tr", "", el("th", "", "Grupa"), el("th", "broj", "Upit računa"), imaRazlike && el("th", "broj", "Svaki red jednom"))),
      el("tbody", "", redovi))),
    t.josGrupa > 0 && el("p", "tiho", `Ima još ${t.josGrupa} grupa.`),
    t.preKraja && el("p", "tiho", "Ovo je međurezultat, pre poslednjeg dela upita (HAVING, izrazi, LIMIT ili spoljni upit)."),
  ];
}

function nalaz(p, saBlokom) {
  const t = p.trag;
  const naslov = {
    FanOut: `${p.agregat} računa iste redove više puta`,
    Safe: `${p.agregat} je ispravan`,
    Unknown: `Za ${p.agregat} se ne zna koji red se meri`,
  }[p.vrsta];

  let opis = p.objasnjenje[0].toUpperCase() + p.objasnjenje.slice(1) + ".";
  if (p.vrsta === "FanOut" && t) {
    opis = t.najvisePuta > 1
      ? `Red iz ${t.izvor} se posle spoja sa ${t.spojeno} pojavi i do ${puta(t.najvisePuta)}, pa njegova vrednost svaki put ponovo uđe u ${p.funkcija}.`
      : `U ovim podacima se nijedan red ne ponavlja, ali šema dozvoljava više redova iz ${t.spojeno} za jedan red iz ${t.izvor}. Čim se pojave, rezultat će biti pogrešan.`;
  }
  return el("article", `nalaz ${p.vrsta}`,
    el("p", "stanje", STANJE[p.vrsta].puno), el("h2", "", naslov), el("p", "", opis),
    saBlokom && el("p", "tiho", `Deo upita: ${p.blok}`),
    p.pretpostavke.map((x) => el("p", "tiho", `Važi samo dok je ${x}.`)),
    t ? [...trag(p), ...grupe(p)] : el("p", "tiho", p.bezTraga));
}

function dugmeKopiraj(sql) {
  const d = el("button", "tekstualno", "Kopiraj");
  d.type = "button";
  d.addEventListener("click", async () => {
    try { await navigator.clipboard.writeText(sql); d.textContent = "Kopirano"; }
    catch { d.textContent = "Kopiranje nije uspelo"; }
    setTimeout(() => { d.textContent = "Kopiraj"; }, 1600);
  });
  return d;
}

function popravka(o) {
  if (!o.izabrana) return [];
  return [
    el("h3", "", "Ispravljen upit"),
    el("div", "uz-sql", el("p", "tiho", `${o.izabrana.strategija[0].toUpperCase()}${o.izabrana.strategija.slice(1)}, ${o.izabrana.ishod}.`), dugmeKopiraj(o.izabrana.sql)),
    el("pre", "sql", o.izabrana.sql),
    el("h3", "", "Šta vraća ispravljen upit"),
    tabela(o.ispravljenRezultat.kolone, o.ispravljenRezultat.redovi),
  ];
}

const cvor = (c) => el("li", "", el("b", "", c.vrsta), ` ${c.opis}`, c.deca.length > 0 && el("ul", "", c.deca.map(cvor)));

function ostalo(o, p) {
  const drugi = (o.popravke ?? []).filter((x) => x.sql !== o.izabrana?.sql);
  const k = o.kontraprimer;
  return el("div", "ostalo",
    p && p.koraci.length > 0 && detalji(`Koraci dokaza za ${p.agregat}`, el("ol", "", p.koraci.map((x) => el("li", "", x))), el("p", "tiho", `Zaključak: ${p.objasnjenje}.`)),
    k && detalji("Najmanja baza na kojoj se greška vidi", el("pre", "sql", k.podaci), el("p", "", `Tačno: ${k.tacno}`), el("p", "", `Upit vraća: ${k.upit}`)),
    drugi.length > 0 && detalji("Drugi načini popravke", drugi.flatMap((x) => [el("p", "", `${x.strategija}, ${x.ishod}`), el("pre", "sql", x.sql)])),
    o.kljucevi.length > 0 && detalji("Da li u šemi samo nedostaje ključ?", el("ul", "", o.kljucevi.map((x) => el("li", "", x)))),
    o.napomene.length > 0 && detalji("Redovi koje INNER JOIN izbacuje", el("ul", "", o.napomene.map((x) => el("li", "", x))),
      el("p", "tiho", "Ako treba da ostanu u rezultatu, upotrebi LEFT JOIN. Ako je izbacivanje namerno, sve je u redu.")),
    detalji("Šta vraća tvoj upit", tabela(o.rezultat.kolone, o.rezultat.redovi)),
    detalji("Plan upita", o.blokovi.flatMap((b) => [
      o.blokovi.length > 1 && el("p", "tiho", b.kljuc ? `${b.naziv}, ${b.kljuc}` : b.naziv),
      el("ul", "stablo", cvor(b.plan))])));
}

// ---------------------------------------------------------------- ceo prikaz

function poruka(naslov, tekst, dodatak) {
  odgovor = null;
  $("izlaz").replaceChildren(el("article", "nalaz", el("h2", "", naslov), el("p", "", tekst), dodatak && el("p", "tiho", dodatak)));
  $("najava").textContent = `${naslov}. ${tekst}`;
  povezi();
}

function prikaziGresku(g) {
  if (g.vrsta === "baza") {
    otvori(g.gde);
    nacrtaj(g.gde, [g.mesto], "greska");
    napomenaUzUpit("Označena naredba nije prošla. Naredbe posle nje nisu izvršene.", true);
    poruka(g.faza, g.poruka, g.savet);
    return;
  }
  const mesto = g.vrsta === "neispravno" ? mestoGreske(g.poruka) : null;
  nacrtajUpit(mesto ? [mesto.raspon] : [], "greska");
  napomenaUzUpit(mesto ? `Parser je stao na označenom mestu, u ${mesto.red}. redu.` : "", true);
  poruka(g.faza, g.poruka, {
    nepodrzano: "Upit može da bude ispravan SQL, ali ga alat ne analizira, pa ga ne proglašava ni ispravnim ni pogrešnim.",
  }[g.vrsta]);
}

function prikazi() {
  const o = odgovor;
  if (o.presude.length === 0) {
    nacrtajUpit();
    napomenaUzUpit("");
    $("izlaz").replaceChildren(el("article", "nalaz", el("h2", "", "Upit nema agregat"),
      el("p", "", "Ništa se ne sabira i ne broji, pa ponovljeni redovi ne mogu da pokvare zbir.")), ostalo(o, null));
    povezi();
    return;
  }

  const p = o.presude[izabrani];
  const biraci = o.presude.map((x, i) => {
    const d = el("button", "", el("code", "", x.agregat), el("small", x.vrsta, `${STANJE[x.vrsta].znak} ${STANJE[x.vrsta].kratko}`));
    d.type = "button";
    d.setAttribute("aria-pressed", i === izabrani);
    d.addEventListener("click", () => { izabrani = i; prikazi(); $("izlaz").querySelectorAll(".agregati button")[i].focus(); });
    return d;
  });

  nacrtajUpit(p.oznake);
  napomenaUzUpit(p.oznake.length > 0 ? `Označeni deo ponavlja redove koje sabira ${p.agregat}.` : "");
  const izbor = el("div", "agregati", biraci);
  izbor.setAttribute("role", "group");
  izbor.setAttribute("aria-label", "Agregati u upitu");
  $("izlaz").replaceChildren(...[o.presude.length > 1 && izbor, nalaz(p, o.blokovi.length > 1), ...popravka(o), ostalo(o, p)].filter(Boolean));
  $("najava").textContent = `${STANJE[p.vrsta].kratko}: ${p.agregat}`;
  povezi();
}

// Linija od označenog dela upita do prvog reda koji se ponavlja.
function povezi() {
  const putanja = $("veza").firstElementChild;
  if (deo !== "sql") { putanja.setAttribute("d", ""); return; }
  const oznaka = $("odraz-sql").querySelector("mark:not(.greska)");
  const cilj = $("izlaz").querySelector(".ima-ponavljanja .polazni");
  if (!oznaka || !cilj) { putanja.setAttribute("d", ""); return; }
  const okvir = $("radna").getBoundingClientRect();
  const redovi = oznaka.getClientRects();
  const od = redovi[0];
  const ka = cilj.getBoundingClientRect();
  const x1 = od.right - okvir.left, y1 = od.top + od.height / 2 - okvir.top;
  const x2 = ka.left - okvir.left - 8, y2 = ka.top + ka.height / 2 - okvir.top;
  const xs = $("izlaz").getBoundingClientRect().left - okvir.left + 18;
  putanja.setAttribute("d", `M${x1} ${y1}H${xs}V${y2}H${x2}`);
}

const redova = (n) => (n % 10 === 1 && n % 100 !== 11 ? `${n} red` : [2, 3, 4].includes(n % 10) && ![12, 13, 14].includes(n % 100) ? `${n} reda` : `${n} redova`);

function prikaziTabele(tabele) {
  $("naslov-tabela").parentElement.hidden = tabele.length === 0;
  $("tabele").replaceChildren(...tabele.map((t) => el("div", "", el("dt", "", t.naziv),
    el("dd", "", t.kolone.flatMap((k, i) => [i > 0 && ", ", t.kljuc.includes(k) ? el("u", "", k) : k]), ` (${redova(t.brojRedova)})`))));
}

function prikaziBazu(tabele) {
  if (tabele.length === 0) { uputstvo(); return; }
  const dalje = el("button", "", "Napiši upit");
  dalje.type = "button";
  dalje.addEventListener("click", () => { otvori("sql"); $("sql").focus(); });
  $("izlaz").replaceChildren(
    el("article", "nalaz", el("h2", "", "Baza je napravljena"), el("p", "", "Ovo je sadržaj posle svih naredbi iz delova Tabele i Podaci.")),
    ...tabele.flatMap((t) => [el("h3", "", `${t.naziv}, ${redova(t.brojRedova)}`), tabela(t.podaci.kolone, t.podaci.redovi),
      t.brojRedova > t.podaci.redovi.length && el("p", "tiho", `Prikazano je prvih ${t.podaci.redovi.length}.`)]).filter(Boolean),
    el("p", "radnje", dalje));
  $("najava").textContent = `Baza je napravljena. Broj tabela: ${tabele.length}.`;
}

function uputstvo() {
  odgovor = null;
  $("izlaz").replaceChildren(el("article", "nalaz", el("h2", "", "Baza je prazna"),
    el("ol", "koraci",
      el("li", "", "U delu Tabele napiši CREATE TABLE naredbe. Navedi PRIMARY KEY i UNIQUE, jer alat iz njih zaključuje koji red može da se ponovi."),
      el("li", "", "U delu Podaci unesi nekoliko redova sa INSERT. Greška se vidi tek kad jedan red ima više parova u drugoj tabeli."),
      el("li", "", "U delu Upit napiši SELECT sa JOIN i SUM, COUNT ili AVG, pa pritisni Analiziraj.")),
    el("p", "tiho", "Baza je SQLite. Sve što napišeš ovde čuva se samo u ovom pregledaču.")));
  povezi();
}

// Zajednički tok za oba dugmeta: javi čekanje, pozovi server, odbaci zakasneo odgovor.
async function pozovi(adresa, dodatno, prikaziOdgovor) {
  const broj = ++zahtev;
  // Kratka analiza se ne najavljuje, da stranica ne bi treperila.
  const cekanje = setTimeout(() => {
    $("izlaz").setAttribute("aria-busy", "true");
    $("izlaz").prepend(el("p", "cekanje", "Pravim bazu i proveravam upit."));
  }, 200);

  try {
    const r = await fetch(adresa, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ sema: $("sema").value, podaci: $("podaci").value, ...dodatno }),
    });
    if (!r.ok) throw new Error(`Server je vratio ${r.status}. Pogledaj poruku u terminalu.`);
    const o = await r.json();
    if (broj !== zahtev) return;
    POLJA.forEach((p) => nacrtaj(p));
    napomenaUzUpit("");
    if (o.tabele) prikaziTabele(o.tabele);
    if (o.greska) prikaziGresku(o.greska);
    else prikaziOdgovor(o);
  } catch (e) {
    if (broj === zahtev) poruka("Analiza nije završena", e instanceof TypeError ? "Server ne odgovara. Proveri da li je demo pokrenut." : e.message);
  } finally {
    clearTimeout(cekanje);
    if (broj === zahtev) {
      $("izlaz").querySelector(".cekanje")?.remove();
      $("izlaz").setAttribute("aria-busy", "false");
    }
  }
}

async function analiziraj() {
  const sql = $("sql").value;
  if (sql.trim() === "") {
    zahtev++;
    $("izlaz").setAttribute("aria-busy", "false");
    nacrtajUpit();
    napomenaUzUpit("");
    poruka("Upit je prazan", "Upiši SELECT upit ili izaberi primer.");
    return;
  }
  await pozovi("api/analiza", { sql, traziKljuceve: $("kljucevi").checked }, (o) => {
    analizirano = sql;
    odgovor = o;
    izabrani = Math.max(0, o.presude.findIndex((p) => p.vrsta === "FanOut"));
    prikazi();
  });
}

const napraviBazu = () => pozovi("api/baza", {}, (o) => { odgovor = null; prikaziBazu(o.tabele); povezi(); });

const pokreni = () => (deo === "sql" ? analiziraj() : napraviBazu());

function otvori(polje) {
  deo = polje;
  for (const p of POLJA) {
    const jezicak = $(`jezicak-${p}`);
    jezicak.setAttribute("aria-selected", p === polje);
    jezicak.tabIndex = p === polje ? 0 : -1;
    $(`deo-${p}`).hidden = p !== polje;
  }
  $("pokreni").textContent = polje === "sql" ? "Analiziraj" : "Napravi bazu";
  $("izbor-kljuceva").hidden = polje !== "sql";
  napomenaUzUpit("");
  povezi();
}

// ---------------------------------------------------------------- moja baza

// Pregledač može da zabrani čuvanje (privatni prozor). Tada sve radi, samo se ne pamti.
function ucitajMoju() {
  try { return JSON.parse(localStorage.getItem("graincompiler.moja")) ?? {}; } catch { return {}; }
}
function sacuvajMoju() {
  try { localStorage.setItem("graincompiler.moja", JSON.stringify(Object.fromEntries(POLJA.map((p) => [p, $(p).value])))); } catch { /* samo se ne pamti */ }
}

const jeMoja = () => $("primer").value === "moja";

function postavi(tekst) {
  for (const p of POLJA) { $(p).value = tekst[p] ?? ""; nacrtaj(p); }
}

async function otvoriIzbor() {
  if (!jeMoja()) {
    const p = primeri[$("primer").value];
    postavi({ ...primer, sql: p.sql });
    $("pitanje").textContent = p.pitanje;
    $("radnja-baze").textContent = "Kopiraj u Moju bazu i menjaj";
    otvori("sql");
    await analiziraj();
    return;
  }
  const moja = ucitajMoju();
  postavi(moja);
  $("pitanje").textContent = "Tvoje tabele, podaci i upit. Čuvaju se u ovom pregledaču.";
  $("radnja-baze").textContent = "Obriši sve";
  otvori(moja.sql ? "sql" : moja.podaci ? "podaci" : "sema");
  if (moja.sql) await analiziraj();
  else await napraviBazu();
}

// Na telefonu je rezultat ispod editora, pa se posle pokretanja prelazi na njega.
async function analizirajIPokazi() {
  await pokreni();
  if (matchMedia("(max-width: 1000px)").matches) $("izlaz").scrollIntoView();
}

// ---------------------------------------------------------------- događaji

for (const p of POLJA) {
  $(p).addEventListener("input", () => {
    nacrtaj(p);
    povezi();
    if (jeMoja()) sacuvajMoju();
    napomenaUzUpit(p !== "sql" ? "Izmene važe kad ponovo napraviš bazu ili pokreneš upit."
      : odgovor && $("sql").value !== analizirano ? "Upit je izmenjen. Rezultat se odnosi na prethodnu verziju." : "", true);
  });
  $(`jezicak-${p}`).addEventListener("click", () => otvori(p));
}
// Strelice menjaju jezičak, kako tastatura inače radi na ovakvim karticama.
$("jezicci").addEventListener("keydown", (e) => {
  const pomeraj = { ArrowRight: 1, ArrowLeft: -1 }[e.key];
  if (!pomeraj) return;
  e.preventDefault();
  otvori(POLJA[(POLJA.indexOf(deo) + pomeraj + 3) % 3]);
  $(`jezicak-${deo}`).focus();
});
$("radnja-baze").addEventListener("click", () => {
  if (jeMoja()) {
    if (!confirm("Obrisati tabele, podatke i upit iz Moje baze?")) return;
    postavi({});
    sacuvajMoju();
  } else {
    const moja = ucitajMoju();
    if (POLJA.some((p) => moja[p]?.trim()) && !confirm("Moja baza već ima sadržaj. Zameniti ga ovim primerom?")) return;
    sacuvajMoju();
    $("primer").value = "moja";
  }
  otvoriIzbor();
});
$("forma").addEventListener("submit", (e) => { e.preventDefault(); analizirajIPokazi(); });
$("forma").addEventListener("keydown", (e) => {
  if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) { e.preventDefault(); analizirajIPokazi(); }
});
$("kljucevi").addEventListener("change", pokreni);
$("otvori-podrsku").addEventListener("click", () => $("podrska").showModal());
new ResizeObserver(povezi).observe($("radna"));
document.fonts?.ready.then(povezi);

$("primer").addEventListener("change", otvoriIzbor);

fetch("api/primeri").then((r) => r.json()).then(({ sema, podaci, upiti }) => {
  primeri = upiti;
  primer = { sema, podaci };
  const grupa = el("optgroup", "", upiti.map((u, i) => new Option(u.naziv, i)));
  grupa.label = "Primeri";
  $("primer").append(new Option("Moja baza", "moja"), grupa);
  $("primer").value = "0";
  otvoriIzbor();
}).catch(() => poruka("Primeri nisu učitani", "Server ne odgovara. Proveri da li je demo pokrenut."));

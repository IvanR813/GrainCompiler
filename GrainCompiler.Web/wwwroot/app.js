const $ = (id) => document.getElementById(id);

// Pravi element sa tekstom ili decom. Tekst ide kroz textContent, pa SQL ne može da postane HTML.
function el(tag, klasa, ...deca) {
  const e = document.createElement(tag);
  if (klasa) e.className = klasa;
  e.append(...deca.map((d) => (d instanceof Node ? d : String(d ?? "NULL"))));
  return e;
}

const NASLOV = {
  FanOut: (a) => `${a} računa iste redove više puta`,
  Safe: (a) => `${a} je bezbedan`,
  Unknown: (a) => `${a}: ne može da se utvrdi`,
};

function tabela(kolone, redovi, klasaReda = () => "") {
  const glava = el("tr", "", ...kolone.map((k) => el("th", "", k)));
  const telo = redovi.map((r) => el("tr", klasaReda(r), ...r.map((v) => el("td", typeof v === "number" ? "broj" : "", v))));
  return el("div", "tabela", el("table", "", el("thead", "", glava), el("tbody", "", ...telo)));
}

function presuda(p) {
  const kutija = el("article", `presuda ${p.vrsta}`, el("h2", "", NASLOV[p.vrsta](p.agregat)), el("p", "", p.objasnjenje));
  if (p.vrsta === "FanOut" && p.poredjenja.length > 0) {
    kutija.append(tabela(
      ["Grupa", "Upit vraća", "Svaki red jednom"],
      p.poredjenja.map((x) => [x.grupa || "svi redovi", x.upit, x.bezPonavljanja]),
      (r) => (r[1] === r[2] ? "" : "razlika"),
    ));
  }
  if (p.koraci.length > 0) {
    kutija.append(el("details", "", el("summary", "", "Koraci dokaza"), el("ol", "", ...p.koraci.map((k) => el("li", "", k)))));
  }
  return kutija;
}

const stablo = (c) => el("li", "", el("span", "cvor", el("b", "", c.vrsta), ` ${c.opis}`), ...(c.deca.length ? [el("ul", "", ...c.deca.map(stablo))] : []));

function prikazi(o) {
  if (o.greska) {
    $("izlaz").replaceChildren(el("article", "presuda Unknown", el("h2", "", o.greska.faza), el("p", "", o.greska.poruka)));
    return;
  }
  const bezAgregata = el("article", "presuda", el("h2", "", "Upit nema agregat"), el("p", "", "Nema šta da se umnoži, pa nema ni presude."));
  $("izlaz").replaceChildren(
    ...(o.presude.length ? o.presude.map(presuda) : [bezAgregata]),
    el("h3", "", "Šta vraća baza"), tabela(o.rezultat.kolone, o.rezultat.redovi),
    el("h3", "", "Plan upita"), el("ul", "stablo", stablo(o.plan)),
  );
}

async function analiziraj() {
  try {
    const r = await fetch("api/analiza", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ sema: $("sema").value, sql: $("sql").value }),
    });
    if (!r.ok) throw new Error(`Server je vratio ${r.status}.`);
    prikazi(await r.json());
  } catch (e) {
    prikazi({ greska: { faza: "Analiza nije završena", poruka: e.message } });
  }
}

$("forma").addEventListener("submit", (e) => { e.preventDefault(); analiziraj(); });
$("forma").addEventListener("keydown", (e) => {
  if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) { e.preventDefault(); analiziraj(); }
});

fetch("api/primeri").then((r) => r.json()).then(({ sema, upiti }) => {
  $("sema").value = sema;
  $("primer").append(...upiti.map((u, i) => new Option(u.naziv, i)));
  const izaberi = () => { $("sql").value = upiti[$("primer").value].sql; analiziraj(); };
  $("primer").addEventListener("change", izaberi);
  izaberi();
});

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

function tabela(kolone, redovi) {
  const glava = el("tr", "", ...kolone.map((k) => el("th", "", k)));
  const telo = redovi.map((r) => el("tr", "", ...r.map((v) => el("td", typeof v === "number" ? "broj" : "", v))));
  return el("div", "tabela", el("table", "", el("thead", "", glava), el("tbody", "", ...telo)));
}

function lista(naslov, stavke) {
  return el("details", "", el("summary", "", naslov), el("ol", "", ...stavke.map((x) => el("li", "", x))));
}

function presuda(p, saBlokom) {
  const naslov = el("h2", "", NASLOV[p.vrsta](p.agregat));
  if (saBlokom) naslov.append(el("span", "blok", p.blok));
  const kutija = el("article", `presuda ${p.vrsta}`, naslov, el("p", "", p.objasnjenje));
  p.pretpostavke.forEach((x) => kutija.append(el("p", "pretpostavka", `Važi samo dok je: ${x}`)));
  if (p.koraci.length > 0) kutija.append(lista("Koraci dokaza", p.koraci));
  return kutija;
}

function popravka(o) {
  const delovi = [el("h3", "", `Ispravljen upit: ${o.izabrana.strategija}`), el("p", "tiho", `${o.izabrana.opis}; ${o.izabrana.ishod}.`),
    el("pre", "", o.izabrana.sql), el("h3", "", "Šta vraća ispravljen upit"), tabela(o.ispravljenRezultat.kolone, o.ispravljenRezultat.redovi)];
  const ostale = o.popravke.filter((p) => p.sql !== o.izabrana.sql);
  if (ostale.length > 0) {
    delovi.push(el("details", "", el("summary", "", "Drugi načini popravke"),
      ...ostale.flatMap((p) => [el("p", "", `${p.strategija}: ${p.ishod}`), el("pre", "", p.sql)])));
  }
  return delovi;
}

function kontraprimer(k) {
  return el("details", "", el("summary", "", "Najmanji primer na kom se greška vidi"),
    el("pre", "", k.podaci), el("p", "", `Tačno: ${k.tacno}`), el("p", "", `Upit vraća: ${k.upit}`));
}

const stablo = (c) => el("li", "", el("span", "cvor", el("b", "", c.vrsta), ` ${c.opis}`), ...(c.deca.length ? [el("ul", "", ...c.deca.map(stablo))] : []));

function prikazi(o) {
  if (o.greska) {
    $("izlaz").replaceChildren(el("article", "presuda Unknown", el("h2", "", o.greska.faza), el("p", "", o.greska.poruka)));
    return;
  }
  const viseBlokova = o.blokovi.length > 1;
  const bezAgregata = el("article", "presuda", el("h2", "", "Upit nema agregat"), el("p", "", "Nema šta da se umnoži, pa nema ni presude."));
  $("izlaz").replaceChildren(
    ...(o.presude.length ? o.presude.map((p) => presuda(p, viseBlokova)) : [bezAgregata]),
    ...(o.kontraprimer ? [kontraprimer(o.kontraprimer)] : []),
    ...(o.napomene.length ? [el("article", "presuda Napomena", el("h2", "", "Napomena: INNER JOIN izbacuje redove bez para"),
      ...o.napomene.map((x) => el("p", "", x)), el("p", "tiho", "Ako treba da ostanu, upotrebi LEFT JOIN. Ako je namerno, sve je u redu."))] : []),
    ...(o.kljucevi.length ? [lista("Da li u šemi samo nedostaje ključ?", o.kljucevi)] : []),
    el("h3", "", "Šta vraća tvoj upit"), tabela(o.rezultat.kolone, o.rezultat.redovi),
    ...(o.izabrana ? popravka(o) : []),
    el("h3", "", "Plan upita"), ...o.blokovi.flatMap((b) => [
      ...(viseBlokova ? [el("p", "tiho", b.kljuc ? `${b.naziv} (${b.kljuc})` : b.naziv)] : []),
      el("ul", "stablo", stablo(b.plan)),
    ]),
  );
}

async function analiziraj() {
  try {
    const r = await fetch("api/analiza", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ sema: $("sema").value, sql: $("sql").value, traziKljuceve: $("kljucevi").checked }),
    });
    if (!r.ok) throw new Error(`Server je vratio ${r.status}.`);
    prikazi(await r.json());
  } catch (e) {
    prikazi({ greska: { faza: "Analiza nije završena", poruka: e.message } });
  }
}

$("forma").addEventListener("submit", (e) => { e.preventDefault(); analiziraj(); });
$("kljucevi").addEventListener("change", analiziraj);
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

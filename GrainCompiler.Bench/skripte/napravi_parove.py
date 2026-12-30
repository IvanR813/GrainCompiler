"""Pravi parove upita sa POZNATIM odgovorom: isti spoj, jednom sa fan-out-om, jednom bez njega.

  python napravi_parove.py baze/ parovi.json [najvise parova po bazi]

Par se razlikuje samo u jednoj sitnici (WHERE uslov, jos jedna kolona u GROUP BY), pa se vidi da li alat
razume uslov ili samo oblik spoja. Odgovor se ne uzima od GrainCompiler-a. Svaki upit ima i svoj ispravan
zapis bez spoja ("correct"), pa se oba izvrse na malim slucajnim podacima:
   - "fanout": bar na jednoj bazi mora da se razlikuje;
   - "safe":   ne sme nijednom da se razlikuje.
Par koji ne prodje tu proveru se izbacuje.
"""
import json
import random
import sqlite3
import sys
from pathlib import Path


def q(name):
    return '"' + name.replace('"', '""') + '"'


def tables(db):
    """ime -> (kolone [(ime, tip)], primarni kljuc [imena], strani kljucevi [(kolona, tabela, kolona)])"""
    result = {}
    for (name,) in db.execute("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'").fetchall():
        info = db.execute(f"PRAGMA table_info({q(name)})").fetchall()
        links = {}
        for row in db.execute(f"PRAGMA foreign_key_list({q(name)})").fetchall():
            links.setdefault(row[0], []).append((row[3], row[2], row[4]))
        result[name.lower()] = (name, [(r[1], (r[2] or "").upper()) for r in info],
                                [r[1] for r in sorted(info, key=lambda r: r[5]) if r[5] > 0],
                                [link[0] for link in links.values() if len(link) == 1])
    return result


def number_column(table, skip):
    _, columns, key, links = table
    used = {c.lower() for c in key + [l[0] for l in links] + skip}
    return next((c for c, t in columns if c.lower() not in used and any(x in t for x in ("INT", "REAL", "NUM", "FLOAT", "DEC"))), None)


def kind_of(table, column):
    kind = next(t for c, t in table[1] if c.lower() == column.lower())
    return "text" if any(x in kind for x in ("CHAR", "CLOB", "TEXT")) else "number"


def pairs_for(schema, not_null):
    """(vrsta, bezbedan ili fanout, upit, ispravan zapis)

    Koriste se samo tabele kod kojih je odgovor nesporan i po strogim SQLite pravilima:
      - kljuc deteta je INTEGER PRIMARY KEY ili NOT NULL (tekstualni PRIMARY KEY inace sme da ima vise NULL-ova);
      - strani kljuc i kljuc roditelja su iste vrste (inace broju 1 odgovaraju i tekst '1' i tekst '01').
    """
    children = {}
    for table in schema.values():
        for column, parent, target in table[3]:
            p = schema.get(parent.lower())
            if not p or len(p[2]) != 1 or len(table[2]) != 1 or kind_of(p, p[2][0]) != kind_of(table, column):
                continue
            if any((t[0], t[2][0]) not in not_null and kind_of(t, t[2][0]) != "number" for t in (p, table)):
                continue
            if p and len(p[2]) == 1 and (target or p[2][0]).lower() == p[2][0].lower() and len(table[2]) == 1 and p[0] != table[0]:
                children.setdefault(p[0].lower(), []).append((table, column))

    for parent_name, list_ in children.items():
        parent = schema[parent_name]
        P, pk = q(parent[0]), q(parent[2][0])
        money = number_column(parent, [])
        for child, fk in list_:
            C, cid, f = q(child[0]), q(child[2][0]), q(fk)
            join = f"FROM {P} AS p JOIN {C} AS c ON c.{f} = p.{pk}"
            if money:
                m = q(money)
                has = f"p.{pk} IN (SELECT {f} FROM {C}"
                yield "where", "fanout", f"SELECT SUM(p.{m}) {join}", f"SELECT SUM(p.{m}) FROM {P} AS p WHERE {has})"
                yield "where", "safe", f"SELECT SUM(p.{m}) {join} WHERE c.{cid} = 1", f"SELECT SUM(p.{m}) FROM {P} AS p WHERE {has} WHERE {cid} = 1)"
                yield "group", "fanout", f"SELECT p.{pk}, SUM(p.{m}) {join} GROUP BY p.{pk}", f"SELECT p.{pk}, p.{m} FROM {P} AS p WHERE {has})"
                yield "group", "safe", f"SELECT p.{pk}, c.{cid}, SUM(p.{m}) {join} GROUP BY p.{pk}, c.{cid}", f"SELECT p.{pk}, c.{cid}, p.{m} {join}"
                for kind, keys in (("fanout", f"{f}, {cid}"), ("safe", f)):
                    yield "with", kind, (f"WITH t AS (SELECT {keys}, COUNT(*) AS n FROM {C} GROUP BY {keys}) "
                                         f"SELECT SUM(p.{m}) FROM {P} AS p JOIN t ON t.{f} = p.{pk}"), f"SELECT SUM(p.{m}) FROM {P} AS p WHERE {has})"
        # Dva deteta istog roditelja: uplate umnozavaju porudzbine.
        for (a, fa), (b, fb) in zip(list_, list_[1:]):
            amount = number_column(a, [fa])
            if not amount or a[0] == b[0]:
                continue
            A, B, m, bid = q(a[0]), q(b[0]), q(amount), q(b[2][0])
            join = f"FROM {P} AS p JOIN {A} AS a ON a.{q(fa)} = p.{pk} JOIN {B} AS b ON b.{q(fb)} = p.{pk}"
            right = f"SELECT a.{q(fa)}, SUM(a.{m}) FROM {A} AS a WHERE a.{q(fa)} IN (SELECT {q(fb)} FROM {B}{{0}}) AND a.{q(fa)} IN (SELECT {pk} FROM {P}) GROUP BY a.{q(fa)}"
            yield "deca", "fanout", f"SELECT p.{pk}, SUM(a.{m}) {join} GROUP BY p.{pk}", right.format("")
            yield "deca", "safe", f"SELECT p.{pk}, SUM(a.{m}) {join} WHERE b.{bid} = 1 GROUP BY p.{pk}", right.format(f" WHERE {bid} = 1")


def copies(source, schema, count, seed):
    """Male baze sa istom semom i slucajnim podacima (vrednosti 1-3, da se spojevi pogode)."""
    rnd = random.Random(seed)
    statements = [s for (s,) in source.execute("SELECT sql FROM sqlite_master WHERE type = 'table' AND sql IS NOT NULL AND name NOT LIKE 'sqlite_%'")]
    for _ in range(count):
        db = sqlite3.connect(":memory:")
        for statement in statements:
            db.execute(statement)
        for name, columns, _, _ in schema.values():
            for _ in range(rnd.randint(2, 5)):
                db.execute(f"INSERT OR IGNORE INTO {q(name)} VALUES ({', '.join('?' * len(columns))})", [rnd.randint(1, 3) for _ in columns])
        yield db


def main(folder, out_file, per_database=2):
    result, dropped = [], 0
    for path in sorted(Path(folder).glob("*/*.sqlite")):
        source = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
        schema = tables(source)
        taken = {}
        wanted = []
        not_null = {(name, row[1]) for name, _, _, _ in schema.values()
                    for row in source.execute(f"PRAGMA table_info({q(name)})") if row[3]}
        for kind, expected, sql, correct in pairs_for(schema, not_null):
            if taken.get((kind, expected), 0) >= per_database:
                continue
            taken[kind, expected] = taken.get((kind, expected), 0) + 1
            wanted.append([kind, expected, sql, correct, False])
        for db in copies(source, schema, 60, seed=7):
            for item in wanted:
                rows = [sorted(map(repr, db.execute(s).fetchall())) for s in (item[2], item[3])]
                item[4] |= rows[0] != rows[1]
            db.close()
        for kind, expected, sql, correct, differs in wanted:
            if differs == (expected == "fanout"):
                result.append({"db_id": path.stem, "kind": kind, "expected": expected, "query": sql, "correct": correct})
            else:
                dropped += 1
    json.dump(result, open(out_file, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    print(f"{len(result)} upita -> {out_file} (izbaceno {dropped} koji nisu prosli proveru izvrsavanjem)")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2], int(sys.argv[3]) if len(sys.argv) > 3 else 2)

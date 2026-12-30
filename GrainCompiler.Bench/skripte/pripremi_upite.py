"""Priprema Spider/BIRD upite za poredjenje: "Francuska" u duplim navodnicima postaje 'Francuska'.

  python pripremi_upite.py dev.json baze/ upiti.json

U SQL-u dupli navodnici znace IME, a jednostruki TEKST. Spider mesa jedno i drugo, a SQLite to dozvoljava samo
ako je tako preveden. Isti upit nad istom bazom ostaje samo jednom. Menja se samo ono sto NIJE ime tabele ili kolone u toj bazi, pa se znacenje ne menja.
"""
import json
import re
import sqlite3
import sys
from pathlib import Path


def names_in(path):
    db = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
    names = set()
    for (table,) in db.execute("SELECT name FROM sqlite_master WHERE type IN ('table', 'view')").fetchall():
        names.add(table.lower())
        escaped = table.replace('"', '""')
        names.update(row[1].lower() for row in db.execute(f'PRAGMA table_info("{escaped}")'))
    db.close()
    return names


def main(queries_file, databases, out_file):
    cache, result, seen = {}, [], set()
    for item in json.load(open(queries_file, encoding="utf-8")):
        db_id = item["db_id"]
        path = Path(databases) / db_id / (db_id + ".sqlite")
        if not path.exists():
            continue
        names = cache.setdefault(db_id, None) or names_in(path)
        cache[db_id] = names
        sql = (item.get("query") or item["SQL"]).strip().rstrip(";")

        def fix(match):
            text = match.group(1)
            # Tekst u jednostrukim navodnicima se preskace ceo, da se ne dira dupli navodnik unutar njega.
            if text is None or text.lower() in names:
                return match.group(0)
            return "'" + text.replace("'", "''") + "'"

        sql = re.sub(r"""'(?:[^']|'')*'|"([^"]*)\"""", fix, sql)
        # Spider ima vise pitanja za isti upit; ovde nas zanimaju samo upiti.
        if (db_id, sql) in seen:
            continue
        seen.add((db_id, sql))
        result.append({"db_id": db_id, "query": sql})
    json.dump(result, open(out_file, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    print(f"{len(result)} upita -> {out_file}")


if __name__ == "__main__":
    main(*sys.argv[1:4])

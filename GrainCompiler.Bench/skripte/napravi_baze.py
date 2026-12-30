"""Pravi prazne SQLite baze iz Spider-ovog tables.json (sema bez podataka).

  python napravi_baze.py tables.json baze/

Koristi samo ako nemas prave Spider baze. tables.json ne zna za NOT NULL, a od slozenog primarnog kljuca
pamti samo jednu kolonu, pa su neke tabele ovde "jedinstvenije" nego u stvarnosti. Prave baze su bolje.
"""
import json
import sqlite3
import sys
from pathlib import Path

TYPES = {"number": "INTEGER", "boolean": "INTEGER"}   # sve ostalo (text, time, others) je TEXT


def quote(name):
    return '"' + name.replace('"', '""') + '"'


def main(schema_file, out_dir):
    for schema in json.load(open(schema_file, encoding="utf-8")):
        tables, columns = schema["table_names_original"], schema["column_names_original"]
        keys = {k for item in schema["primary_keys"] for k in (item if isinstance(item, list) else [item])}
        links = dict(schema["foreign_keys"])
        folder = Path(out_dir) / schema["db_id"]
        folder.mkdir(parents=True, exist_ok=True)
        path = folder / (schema["db_id"] + ".sqlite")
        path.unlink(missing_ok=True)
        db = sqlite3.connect(path)
        for t, table in enumerate(tables):
            if table.lower().startswith("sqlite_"):
                continue   # SQLite-ova interna tabela, sama se pravi
            mine = [(i, name) for i, (owner, name) in enumerate(columns) if owner == t]
            parts = [f"{quote(name)} {TYPES.get(schema['column_types'][i], 'TEXT')}" for i, name in mine]
            primary = [quote(name) for i, name in mine if i in keys]
            if primary:
                parts.append(f"PRIMARY KEY ({', '.join(primary)})")
            for i, name in mine:
                if i in links:
                    owner, target = columns[links[i]]
                    parts.append(f"FOREIGN KEY ({quote(name)}) REFERENCES {quote(tables[owner])}({quote(target)})")
            db.execute(f"CREATE TABLE {quote(table)} ({', '.join(parts)})")
        db.commit()
        db.close()


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])

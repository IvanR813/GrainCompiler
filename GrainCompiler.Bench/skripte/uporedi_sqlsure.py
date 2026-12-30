"""Pusta sqlsure na iste upite i poredi ga sa rezultatima GrainCompiler.Bench-a.

  pip install sqlsure   (ili: git clone https://github.com/... i PYTHONPATH na taj folder)
  python uporedi_sqlsure.py upiti.json baze/ rezultati.csv [razlike.csv]

rezultati.csv je fajl koji je napravio GrainCompiler.Bench za ISTI upiti.json.
Kao uzbuna sqlsure-a racunaju se pravila o umnozavanju redova (FANOUT, CHASM, WEIGHTED_AVG), bilo koje ozbiljnosti.
Ostala njegova pravila (npr. ADDITIVITY) traze drugu vrstu greske, pa se ovde ne broje ni za ni protiv.
"""
import csv
import json
import sys
from collections import Counter
from pathlib import Path

from sqlsure import check
from sqlsure.introspect import model_from_sqlite

RULES = {"FANOUT", "CHASM", "WEIGHTED_AVG"}


def sqlsure_answer(sql, model):
    try:
        found = sorted({v.rule for v in check(sql, model)} & RULES)
    except Exception as e:                      # upit koji ne ume da procita
        return "greska", type(e).__name__
    return ("uzbuna", " ".join(found)) if found else ("mirno", "")


def main(queries_file, databases, grain_csv, out_file="razlike.csv"):
    queries = json.load(open(queries_file, encoding="utf-8"))
    grain = {int(r["index"]): r for r in csv.DictReader(open(grain_csv, encoding="utf-8"))}
    models, table, truth, rows = {}, Counter(), Counter(), []

    for i, item in enumerate(queries):
        if i not in grain or grain[i]["status"] == "NoDatabase":
            continue
        db_id = item["db_id"]
        if db_id not in models:
            path = next(p for p in (Path(databases) / db_id / (db_id + ".sqlite"), Path(databases) / (db_id + ".sqlite")) if p.exists())
            models[db_id] = model_from_sqlite(str(path))
        ours = {"Hazard": "uzbuna", "Safe": "mirno", "NoAggregate": "mirno"}.get(grain[i]["status"], "bez odgovora")
        theirs, rules = sqlsure_answer(item.get("query") or item["SQL"], models[db_id])
        table[ours, theirs] += 1
        if item.get("expected"):
            truth["GrainCompiler", item["expected"], ours] += 1
            truth["sqlsure", item["expected"], theirs] += 1
        if ours != theirs:
            rows.append([i, db_id, ours, theirs, rules, item.get("kind", ""), item.get("expected", ""), item.get("query") or item["SQL"], grain[i]["why"]])

    print(f"{'GrainCompiler':<16}{'sqlsure':<12}upita")
    for (ours, theirs), n in table.most_common():
        print(f"{ours:<16}{theirs:<12}{n:>6}")
    if truth:
        print("\nPrema poznatom odgovoru:")
        for tool in ("GrainCompiler", "sqlsure"):
            fan = sum(n for (t, e, _), n in truth.items() if t == tool and e == "fanout")
            safe = sum(n for (t, e, _), n in truth.items() if t == tool and e == "safe")
            print(f"  {tool:<14} nasao {truth[tool, 'fanout', 'uzbuna']}/{fan} stvarnih,  lazna uzbuna na {truth[tool, 'safe', 'uzbuna']}/{safe} bezbednih")
        by_kind = Counter((r[5], r[6], "sqlsure " + r[3]) for r in rows)
        for (kind, expected, what), n in sorted(by_kind.items()):
            print(f"    razlika: {kind:<6} {expected:<7} {what:<16} {n}")
    with open(out_file, "w", encoding="utf-8", newline="") as f:
        w = csv.writer(f)
        w.writerow(["index", "db_id", "grain", "sqlsure", "sqlsure_pravila", "vrsta", "ocekivano", "sql", "grain_obrazlozenje"])
        w.writerows(rows)
    print(f"\nRazlike: {out_file}")


if __name__ == "__main__":
    main(*sys.argv[1:])

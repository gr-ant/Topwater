"""Records what real SQLite answers, for sqlite.test.ts: reads sqlite-cases.json and writes it again with the answers of
this Python's SQLite. Run it on Ubuntu 24.04, whose SQLite (3.45.1) is the one that decides: python3 sqlite-record.py [SQL files]
adds the scripts in the files (a statement a line, scripts apart by a line of ---)."""
import json
import pathlib
import sqlite3
import sys

FILE = pathlib.Path(__file__).with_name("sqlite-cases.json")


def value(v):
    """Text as itself, and what JSON has no type for in an object."""
    if isinstance(v, bytes):
        return {"x": v.hex()}
    if isinstance(v, float):
        return {"r": repr(v)}
    return {"i": str(v)} if isinstance(v, int) else v


def answer(db, sql):
    try:
        cursor = db.execute(sql)
        return [[c[0] for c in cursor.description or []], [[value(v) for v in row] for row in cursor.fetchall()]]
    except (sqlite3.Error, sqlite3.Warning) as e:
        return str(e)


assert sqlite3.sqlite_version == "3.45.1", sqlite3.sqlite_version
scripts = [[sql for sql, _ in script] for script in json.loads(FILE.read_text())] if FILE.exists() else []
for name in sys.argv[1:]:
    scripts += [[line for line in part.split("\n") if line.strip()] for part in pathlib.Path(name).read_text().split("\n---\n")]
out = []
for script in scripts:
    db = sqlite3.connect(":memory:", isolation_level=None)
    db.text_factory = lambda b: b.decode("utf-8", "replace")
    out.append([[sql, answer(db, sql)] for sql in script])
FILE.write_text("[\n" + ",\n".join("[" + ",\n ".join(json.dumps(pair, ensure_ascii=False) for pair in script) + "]" for script in out) + "\n]\n")

"""The root THIRD-PARTY-NOTICES.md is the source; python/ and typescript/ carry byte-identical copies for their packages.

python3 tools/sync_notices.py          rewrite the copies from the root file
python3 tools/sync_notices.py --check  fail (exit 1) when a copy differs; CI runs this in the spec job
"""
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
NAME = "THIRD-PARTY-NOTICES.md"
COPIES = [ROOT / "python" / NAME, ROOT / "typescript" / NAME]


def main(argv):
    source = (ROOT / NAME).read_bytes()
    stale = [c for c in COPIES if not c.is_file() or c.read_bytes() != source]
    if "--check" in argv:
        for c in stale:
            print(f"error: {c.relative_to(ROOT)} differs from {NAME}; run python3 tools/sync_notices.py")
        return 1 if stale else 0
    for c in stale:
        c.write_bytes(source)
        print(f"wrote {c.relative_to(ROOT)}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

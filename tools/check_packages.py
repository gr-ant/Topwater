#!/usr/bin/env python3
"""Checks the .nupkg files in a directory before nuget.org sees them, and that release.yml packs every packable project.

    python3 tools/check_packages.py <dir with .nupkg files>

nuget.org refuses a package whose license expression has an id that is not OSI or FSF approved (preview.10's first
release failed on SQLite's `blessing`), and a package page is poor without a readme, icon, repository and description.
Fails (exit 1) listing every problem.
"""
import re
import sys
import zipfile
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

# SPDX ids (and exceptions) that are OSI or FSF approved; extend when a package really needs another
ACCEPTED = {
    "0BSD", "AFL-3.0", "AGPL-3.0-only", "AGPL-3.0-or-later", "Apache-2.0", "Artistic-2.0", "BSD-2-Clause",
    "BSD-3-Clause", "BSL-1.0", "CC0-1.0", "EPL-2.0", "GPL-2.0-only", "GPL-2.0-or-later", "GPL-3.0-only",
    "GPL-3.0-or-later", "ISC", "LGPL-2.1-only", "LGPL-2.1-or-later", "LGPL-3.0-only", "LGPL-3.0-or-later",
    "MIT", "MIT-0", "MPL-2.0", "MS-PL", "MS-RL", "OFL-1.1", "PostgreSQL", "Python-2.0", "Unlicense", "UPL-1.0",
    "Zlib", "LLVM-exception",
}
KEYWORDS = {"AND", "OR", "WITH"}


def bad_license_ids(expr):
    ids = re.findall(r"[A-Za-z0-9.+-]+", expr)
    return [i for i in ids if i not in KEYWORDS and i.rstrip("+") not in ACCEPTED]


def check_nupkg(path):
    problems = []
    with zipfile.ZipFile(path) as z:
        nuspec = next(n for n in z.namelist() if n.endswith(".nuspec") and "/" not in n)
        meta = ET.fromstring(z.read(nuspec))
    ns = {"n": meta.tag[1:meta.tag.index("}")]}
    md = meta.find("n:metadata", ns)

    def text(tag):
        e = md.find(f"n:{tag}", ns)
        return (e.text or "").strip() if e is not None else ""

    lic = md.find("n:license", ns)
    if lic is None:
        problems.append("no license")
    elif lic.get("type") == "expression":
        problems += [f"license id not OSI/FSF approved: {i}" for i in bad_license_ids(lic.text or "")]
    for tag in ("readme", "icon", "description"):
        if not text(tag):
            problems.append(f"no {tag}")
    repo = md.find("n:repository", ns)
    if repo is None or not repo.get("url"):
        problems.append("no repository url")
    return problems


def packable_projects():
    """src projects with a PackageId that are not IsPackable=false."""
    found = set()
    for proj in (ROOT / "src").glob("*/*.csproj"):
        s = proj.read_text()
        if "<PackageId>" in s and not re.search(r"<IsPackable>\s*false\s*</IsPackable>", s):
            found.add(f"src/{proj.parent.name}")
    return found


def release_loop_projects():
    m = re.search(r"for p in ([^;]+);\s*do", (ROOT / ".github/workflows/release.yml").read_text())
    return set(m.group(1).split()) if m else set()


def self_test():
    assert bad_license_ids("MIT") == []
    assert bad_license_ids("MIT AND blessing") == ["blessing"]
    assert bad_license_ids("Apache-2.0 WITH LLVM-exception") == []
    assert bad_license_ids("LicenseRef-x") == ["LicenseRef-x"]


def main(argv):
    self_test()
    if len(argv) != 2:
        print(__doc__)
        return 2
    failed = False
    packable, loop = packable_projects(), release_loop_projects()
    for p in sorted(packable - loop):
        print(f"release.yml does not pack {p} (add it to the loop, or set IsPackable=false)")
        failed = True
    for p in sorted(loop - packable):
        print(f"release.yml packs {p}, which is not a packable project")
        failed = True
    pkgs = sorted(Path(argv[1]).glob("*.nupkg"))
    if len(pkgs) != len(packable):
        print(f"expected {len(packable)} packages, found {len(pkgs)}")
        failed = True
    for pkg in pkgs:
        problems = check_nupkg(pkg)
        print(f"{'FAIL' if problems else 'ok  '} {pkg.name}")
        for p in problems:
            print(f"     {p}")
        failed = failed or bool(problems)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))

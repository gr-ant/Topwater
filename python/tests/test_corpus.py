"""Runs the shared cases in ../tests/corpus/*.jsonl (see the README there); known differences: skip/python.json."""
import json
import re
import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from topwater import Shell  # noqa: E402

CORPUS = Path(__file__).resolve().parents[2] / "tests" / "corpus"
SKIPS = json.loads((CORPUS / "skip" / "python.json").read_text(encoding="utf-8"))
CASES = {}  # id -> case
for f in sorted(CORPUS.glob("*.jsonl")):
    for line in f.read_text(encoding="utf-8").splitlines():
        if line.strip():
            c = json.loads(line)
            c["area"] = f.stem
            CASES[c["id"]] = c


# Commands this port does not have, from spec/commands: `ports` without "py", or opt-in (`enabledBy`, a C# package).
_SPECS = [json.loads(p.read_text(encoding="utf-8")) for p in (CORPUS.parent.parent / "spec" / "commands").glob("*.json")]
ABSENT = {d["name"] for d in _SPECS if "py" not in d.get("ports", ["py"]) or "enabledBy" in d}
# words that may precede the command word of a simple command
_WRAPPERS = {"!", "if", "then", "do", "else", "elif", "while", "until", "time", "exec", "sudo", "xargs", "env", "nohup", "timeout"}
_SHEBANG = re.compile(r"#!(?:/\S*/)?(?:env\s+)?([\w.+-]+)")
_SIMPLE = re.compile(r"(?:^|[;&|(){}`\n]|\$\()[ \t]*([^\s;&|(){}`]+(?:[ \t]+[^\s;&|(){}`]+)*)")


def absent_command(case):
    """The first command of the case's setup or script that this port lacks, or None. A rough read of the text, so it
    only counts a word that starts a command (after `;`, `|`, `&&`, `$(`, a newline, ... and wrappers like `xargs`), or a
    `#!` interpreter."""
    for text in (case.get("setup") or "", case["script"]):
        for m in _SHEBANG.finditer(text):
            if m.group(1) in ABSENT:
                return m.group(1)
        for m in _SIMPLE.finditer(text):
            words = m.group(1).split()
            while words and (words[0] in _WRAPPERS or re.match(r"\w+=", words[0]) or re.match(r"\d", words[0])):
                words.pop(0)
            if words and words[0] in ABSENT:
                return words[0]
    return None


def _params():
    for id, c in CASES.items():
        reason = SKIPS.get(id) or SKIPS.get(c["area"])
        if not reason and (cmd := absent_command(c)):
            reason = f"{cmd} is not in this port (spec ports/enabledBy)"
        yield pytest.param(c, id=id, marks=pytest.mark.skip(reason=reason) if reason else ())


@pytest.mark.parametrize("case", list(_params()))
def test_case(case):
    sh = Shell()
    sh.run("mkdir -p /tmp/w && cd /tmp/w && hash -r")
    if case.get("setup"):
        sh.run(case["setup"])
    r = sh.run(case["script"])
    if case.get("toolOutput") is not None:
        assert r.to_tool_output() == case["toolOutput"]
        return
    assert r.stdout == case["stdout"]
    if isinstance(case.get("exitCode"), int):
        assert r.exit_code == case["exitCode"], r.stderr
    if isinstance(case.get("quiet"), bool):
        assert case["quiet"] == (r.stderr == ""), f"stderr: {r.stderr!r}"


def test_skip_list_names_real_cases():
    areas = {c["area"] for c in CASES.values()}
    assert [k for k in SKIPS if k not in CASES and k not in areas] == []

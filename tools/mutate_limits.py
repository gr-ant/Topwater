#!/usr/bin/env python3
"""Mutation test for the resource limits (decision 074).

Deletes one limit call at a time (a memory charge, a deadline, stack or cancellation check) from the C# sources,
rebuilds, and runs the tests that should notice: LimitTests, the budget-invariant theory and the grammar fuzzer's
fixed seed. A mutant the tests still pass is a *survivor*: either the call is dead, or no test reaches the path it
guards. The report lists the survivors with their file and line.

    python3 tools/mutate_limits.py --list                  # the mutants, without building anything
    python3 tools/mutate_limits.py                         # all of them (hours: see --help)
    python3 tools/mutate_limits.py --only Awk.cs --max 3   # a few, to try it out

The call names are patterns (--call, repeatable), so the script follows a rename such as the central CallBudget's
Retain/Step/Depth: `--call Retain --call Step --call Depth`. Only calls that are whole statements are deleted; a call
inside an expression is listed as skipped. The files are edited in place and restored after each mutant, also on
Ctrl-C; run it on a clean checkout.
"""

import argparse
import json
import os
import re
import signal
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_CALLS = ["Charge", "ChargeVariable", "CheckDeadline", "CheckStack", "ThrowIfCancellationRequested"]
DEFAULT_PATHS = ["src/Topwater", "src/Topwater.PowerShell", "src/Topwater.Sqlite", "src/Topwater.Python"]
DEFAULT_FILTER = "FullyQualifiedName~LimitTests|FullyQualifiedName~BudgetInvariantTests|FullyQualifiedName~GrammarFuzzTests"


def find_mutants(paths, calls):
    """Yields (file, offset, end, line, text, replacement) for each call that is a whole statement, and skipped ones."""
    names = "|".join(re.escape(c) for c in calls)
    call = re.compile(r"(?<![\w.])((?:[A-Za-z_]\w*\??\.)*(?:" + names + r"))\(")
    mutants, skipped = [], []
    for base in paths:
        for path in sorted((ROOT / base).rglob("*.cs")):
            if "/obj/" in str(path) or "/bin/" in str(path):
                continue
            src = path.read_text(encoding="utf-8")
            for m in call.finditer(src):
                line = src.count("\n", 0, m.start()) + 1
                line_start = src.rfind("\n", 0, m.start()) + 1
                if src[line_start:m.start()].lstrip().startswith("//"):
                    continue
                end = close_paren(src, m.end() - 1)
                if end is None:
                    continue
                after = src[end:].lstrip(" ")
                prefix = src[line_start:m.start()].rstrip()
                text = src[m.start():end]
                if after.lstrip().startswith(("{", "=>")):
                    continue  # a definition
                if not after.startswith(";"):
                    skipped.append((rel(path), line, text))
                    continue  # a call inside an expression
                semi = end + (len(src[end:]) - len(after))
                if prefix.endswith("=>"):
                    # an expression-bodied member: `void Check() => x.Call();` becomes `void Check() { }`
                    mutants.append((rel(path), line_start + len(prefix) - 2, semi + 1, line, text, "{ }"))
                elif prefix == "" or prefix[-1] in "{};":
                    mutants.append((rel(path), m.start(), semi + 1, line, text, ""))
                else:
                    skipped.append((rel(path), line, text))
    return mutants, skipped


def close_paren(src, open_index):
    depth = 0
    i = open_index
    while i < len(src):
        c = src[i]
        if c == '"' or c == "'":
            i = skip_literal(src, i)
            continue
        if c == "(":
            depth += 1
        elif c == ")":
            depth -= 1
            if depth == 0:
                return i + 1
        i += 1
    return None


def skip_literal(src, i):
    quote = src[i]
    verbatim = i > 0 and src[i - 1] == "@"
    i += 1
    while i < len(src) and src[i] != quote:
        if src[i] == "\\" and not verbatim:
            i += 1
        i += 1
    return i + 1


def rel(path):
    return str(path.relative_to(ROOT))


def failures(out):
    """The failed test cases a dotnet test run names, with their arguments, and the hostile-input and fuzz cases
    (BudgetInvariantTests, GrammarFuzzTests) that broke the budget, so one flaky case does not hide the others."""
    tests = set(re.findall(r"^\s+Failed (Topwater\..+?) \[[^\]]*\]$", out, re.M))
    cases = set(re.findall(r"^(?:\[xUnit[^\]]*\])?\s*(\S+/\S+|fuzz-\d+-\d+): (?:managed heap|host error|ran \d|hung|crashed|threw)", out, re.M))
    if cases:
        tests = {t for t in tests if not t.endswith(("EveryCommandStaysInItsBudgetUnderHostileInput", "RandomScriptsStayInTheirBudget"))}
    return tests | cases


def run(cmd, timeout):
    # its own process group, so a timeout also stops the test host and the probe children it started
    p = subprocess.Popen(cmd, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, start_new_session=True)
    try:
        out, _ = p.communicate(timeout=timeout)
        return p.returncode, out
    except subprocess.TimeoutExpired:
        os.killpg(p.pid, signal.SIGKILL)
        out, _ = p.communicate()
        return "timeout", out


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0], epilog="A full run (about 130 mutants) takes several hours: each mutant rebuilds the core library and its dependents (about 1 min) and runs the tests (2-4 min).")
    ap.add_argument("--call", action="append", help="a limit call's method name (repeatable; default: %s)" % ", ".join(DEFAULT_CALLS))
    ap.add_argument("--path", action="append", help="a source directory to mutate (repeatable; default: %s)" % ", ".join(DEFAULT_PATHS))
    ap.add_argument("--filter", default=DEFAULT_FILTER, help="the dotnet test filter that must kill each mutant")
    ap.add_argument("--framework", default="net10.0")
    ap.add_argument("--only", help="mutate only files whose path contains this")
    ap.add_argument("--shard", help="K/N: run every Nth mutant starting at the Kth (0-based), to split a run across machines")
    ap.add_argument("--max", type=int, help="stop after this many mutants")
    ap.add_argument("--timeout", type=int, default=1200, help="seconds for one mutant's tests; a hang counts as killed")
    ap.add_argument("--list", action="store_true", help="list the mutants and the skipped calls, then stop")
    ap.add_argument("--json", help="also write the results to this file")
    args = ap.parse_args()

    mutants, skipped = find_mutants(args.path or DEFAULT_PATHS, args.call or DEFAULT_CALLS)
    if args.only:
        mutants = [m for m in mutants if args.only in m[0]]
    if args.shard:
        k, n = (int(x) for x in args.shard.split("/"))
        mutants = mutants[k::n]
    if args.max:
        mutants = mutants[: args.max]
    if args.list:
        for f, _, _, line, text, _ in mutants:
            print(f"{f}:{line}: {text}")
        for f, line, text in skipped:
            print(f"skipped (inside an expression) {f}:{line}: {text}")
        print(f"{len(mutants)} mutants, {len(skipped)} skipped")
        return 0

    project = "tests/Topwater.Tests/Topwater.Tests.csproj"
    build = ["dotnet", "build", project, "-c", "Release", "-f", args.framework, "--no-restore", "-v", "q", "-nologo"]
    test = ["dotnet", "test", project, "-c", "Release", "-f", args.framework, "--no-build", "--filter", args.filter]
    code, out = run(build, 1800)
    if code != 0:
        print(out[-3000:])
        print("the unmutated tree does not build")
        return 2
    # A test case that fails on the unmutated tree (a flaky one) would "kill" every mutant, so its failures are ignored:
    # a mutant is killed by a failure outside this set, a timeout, or a run that fails without naming a test.
    flaky = set()
    for _ in range(3):
        code, out = run(test, args.timeout)
        if code == 0:
            break
        failed = failures(out)
        if not failed:
            print(out[-3000:])
            print("the tests fail before any mutation; fix that first")
            return 2
        flaky |= failed
    for t in sorted(flaky):
        print(f"warning: fails without any mutation, so its failures are ignored: {t}")

    originals = {}

    def restore():
        for f, text in originals.items():
            (ROOT / f).write_text(text, encoding="utf-8")
        originals.clear()

    signal.signal(signal.SIGTERM, lambda *_: (restore(), sys.exit(130)))
    results = []
    started = time.time()
    try:
        for n, (f, start, end, line, text, replacement) in enumerate(mutants, 1):
            src = (ROOT / f).read_text(encoding="utf-8")
            originals[f] = src
            (ROOT / f).write_text(src[:start] + replacement + src[end:], encoding="utf-8")
            t = time.time()
            code, out = run(build, 1800)
            new = set()
            if code != 0:
                verdict = "uncompilable"
            else:
                code, out = run(test, args.timeout)
                new = failures(out) - flaky
                verdict = "killed" if new or code == "timeout" or (code != 0 and not failures(out)) else "SURVIVED"
            restore()
            results.append({"file": f, "line": line, "call": text, "verdict": verdict, "seconds": round(time.time() - t),
                            "killedBy": sorted(new)[:5]})
            print(f"[{n}/{len(mutants)}] {verdict:12} {f}:{line}: {text}  ({round(time.time() - t)} s)", flush=True)
    finally:
        restore()
        run(build, 1800)  # leave the binaries matching the sources

    survivors = [r for r in results if r["verdict"] == "SURVIVED"]
    print(f"\n{len(results)} mutants in {round((time.time() - started) / 60)} min: "
          f"{sum(r['verdict'] == 'killed' for r in results)} killed, {len(survivors)} survived, "
          f"{sum(r['verdict'] == 'uncompilable' for r in results)} uncompilable, {len(skipped)} calls skipped")
    for r in survivors:
        print(f"  survived: {r['file']}:{r['line']}: {r['call']}")
    if args.json:
        Path(args.json).write_text(json.dumps({"results": results, "skipped": [list(s) for s in skipped]}, indent=1))
    return 1 if survivors else 0


if __name__ == "__main__":
    sys.exit(main())

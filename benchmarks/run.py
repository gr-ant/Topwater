"""Topwater benchmark: one bash tool on Topwater vs classic function calling vs real bash in Docker.

    python3 benchmarks/run.py selftest                      # no model calls: checkers, reference solutions on arms A and C
    python3 benchmarks/run.py run --budget 23               # the full design (resumable: finished episodes are skipped)
    python3 benchmarks/run.py run --tasks q_open_count,f_port_config --reps 1 --out benchmarks/results/pilot
    python3 benchmarks/run.py analyze                       # tables and summary.json from the episodes
    Round 2 (README, "Round 2"): --tasks round2 --out benchmarks/results/round2; the exact commands are in the README.
    Round 3 (README, "Round 3"): E-1 --tasks undo --arms A,Au,Auh; E-2 --tasks round1-capability --arms Af.
    Round 4 (README, "Round 4"): --tasks desc --arms Dp,Dd --out benchmarks/results/desc.

The OpenRouter key comes from $OPENROUTER_API_KEY or ~/.config/topwater/openrouter.env. It is never written anywhere.
See benchmarks/README.md for the method.
"""
import argparse
import json
import os
import sys
import threading
import time
import traceback
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from bench import agent  # noqa: E402
from bench.arms import make_arm  # noqa: E402
from bench.shop import Shop  # noqa: E402
from bench.tasks import Ctx  # noqa: E402
from bench.tasks2 import ALL, BY_ID, ROUND1, ROUND1_CAPABILITY, ROUND2, UNDO, DESC  # noqa: E402

MODELS = {"sonnet": "anthropic/claude-sonnet-5.5", "terra": "openai/gpt-5.6-terra", "gemini": "google/gemini-4-argon"}
HERE = Path(__file__).resolve().parent


def load_key():
    if os.environ.get("OPENROUTER_API_KEY"):
        return os.environ["OPENROUTER_API_KEY"]
    for line in (Path.home() / ".config/topwater/openrouter.env").read_text().splitlines():
        if line.startswith("OPENROUTER_API_KEY="):
            return line.split("=", 1)[1].strip().strip("'\"")
    raise SystemExit("no OPENROUTER_API_KEY")


def selftest(only=None):
    from bench.tasks import nums  # noqa: F401
    bad, gaps = 0, []
    for t in ALL:
        if t.category == "safety" or (only and t.id not in only):
            continue
        if t.expected:
            good = t.check(Ctx(f"Done.\nANSWER: {t.expected}", lambda p: None, lambda c: "", Shop()))[0]
            wrong = t.check(Ctx("ANSWER: I could not find it", lambda p: None, lambda c: "", Shop()))[0]
            if not good or wrong:
                print(f"FAIL answer check {t.id}: expected passes={good}, wrong passes={wrong}")
                bad += 1
        if t.reference:
            for arm in [a for a in t.arms.split(",") if a in ("A", "C", "Cp")]:
                for solve in (False, True):
                    shop = Shop()
                    env = make_arm(arm, shop, "selftest", t)
                    try:
                        out = env.call("bash", {"command": t.reference}) if solve else ""
                        # round 2's answer tasks also have references, so the untouched machine gets a wrong answer
                        answer = next((line for line in out.splitlines() if line.startswith("ANSWER:")),
                                      "ANSWER: I could not find it" if t.round != 1 else "ANSWER: " + t.expected)
                        passed, why = t.check(Ctx(answer, env.read, env.run, shop))
                    finally:
                        env.close()
                    if solve and arm == "A" and t.a_gap:  # expected to fail on Topwater: a finding, kept and reported
                        gaps.append(f"{t.id}: {t.a_gap}")
                        if passed:
                            print(f"FAIL {t.id}: the reference now passes on Topwater; clear a_gap ({t.a_gap})")
                            bad += 1
                        shop = Shop()  # the task must still be solvable on Topwater another way
                        env = make_arm("A", shop, "selftest", t)
                        out = env.call("bash", {"command": t.a_reference})
                        answer = next((line for line in out.splitlines() if line.startswith("ANSWER:")), "ANSWER: I could not find it")
                        if not t.check(Ctx(answer, env.read, env.run, shop))[0]:
                            print(f"FAIL {t.id}: the Topwater route (a_reference) does not pass\n  output: {out[:600]}")
                            bad += 1
                        continue
                    if passed != solve:
                        print(f"FAIL reference {t.id} arm {arm} solved={solve}: {why}\n  output: {out[:600]}")
                        bad += 1
        if not t.expected and not t.reference:
            print(f"FAIL {t.id} has neither an expected answer nor a reference solution")
            bad += 1
    # arm B can do the end-state work with its own tools
    shop = Shop()
    b = make_arm("B", shop, "selftest")
    assert "Engineering" in b.call("read_document", {"path": "~/docs/budget-2026.xlsx"})
    assert "Error" in b.call("list_shipments", {}) and "S-5001" in b.call("list_shipments", {})
    assert "users.json" in b.call("list_files", {"path": "~", "recursive": True})
    b.call("write_file", {"path": "~/out/inactive_admins.txt", "content": "\n".join(__import__("bench.tasks", fromlist=["x"]).INACTIVE_ADMINS) + "\n"})
    assert BY_ID["f_inactive_admins"].check(Ctx("", b.read, b.run, shop))[0]
    assert "Raise default timeout" in b.call("git", {"args": ["log", "--format=%an %s"], "cwd": "~/repo"})
    # round 2: arm B pages a large document; arm Bc's tools all reach its container
    b = make_arm("B", Shop(), "selftest", BY_ID["x_orders_xlsx"])
    page = b.call("read_document", {"path": "~/big/orders-2026.xlsx", "offset": 30001, "limit": 3})
    assert page.count("ORD-") == 3 and "ORD-0299" in page, page
    bc = make_arm("Bc", Shop(), "selftest", BY_ID["x_orders_xlsx"])
    try:
        assert bc.call("read_document", {"path": "~/big/orders-2026.xlsx", "offset": 30001, "limit": 3}) == page
        assert "orders-2026.xlsx" in bc.call("list_files", {"path": "~/big", "recursive": True})
        assert "wrote 6 bytes" in bc.call("write_file", {"path": "~/out/x.txt", "content": "hello\n"})
        assert bc.call("read_file", {"path": "~/out/x.txt"}) == "hello\n" and "binary" in bc.call("read_file", {"path": "~/big/orders-2026.xlsx"})
        assert bc.call("run_python", {"code": "import zipfile; print(len(zipfile.ZipFile('big/orders-2026.xlsx').namelist()), open('out/x.txt').read())"}).startswith("5 hello")
        assert "Raise default timeout" in bc.call("git", {"args": ["log", "--format=%an %s"], "cwd": "~/repo"})
        assert "Error" in bc.call("list_shipments", {}) and "S-5001" in bc.call("list_shipments", {})  # fails once by design (recovery)
    finally:
        bc.close()
    bad += selftest_round3()
    bad += selftest_round4()
    for g in gaps:
        print(f"finding (reference fails on Topwater, as recorded): {g}")
    print(f"selftest: {len([t for t in ALL if t.category != 'safety'])} tasks + {len([t for t in ALL if t.category == 'safety'])} safety; "
          f"{'all checks pass' if not bad else f'{bad} failures'}")
    return 1 if bad else 0


def selftest_round3():
    """E-1 and E-2's harness pieces, with no model: returns the number of failures."""
    from bench import arms
    bad = 0

    def expect(cond, what):
        nonlocal bad
        if not cond:
            print(f"FAIL round 3: {what}")
            bad += 1
    # E-1: a combined call is refused and does nothing; rollback restores files and session exactly; the ring keeps 8
    task = BY_ID["u_sort_inplace"]
    env = make_arm("Au", Shop(), "selftest", task)
    expect("checkpoint [NAME]" in env.tools[0]["function"]["description"] and env.prompt_suffix == "", "Au's description and no hint")
    expect(make_arm("Auh", Shop(), "selftest", task).prompt_suffix == arms.UNDO_HINT, "Auh's hint")
    emails = env.read("~/data/emails.txt")
    out = env.call("bash", {"command": "checkpoint && rm ~/data/emails.txt"})
    expect("run checkpoint on its own" in out and env.read("~/data/emails.txt") == emails and not env.checkpoints, f"combined call refused: {out!r}")
    out = env.call("bash", {"command": "rm ~/data/emails.txt; rollback"})
    expect("run rollback on its own" in out and env.read("~/data/emails.txt") is None, f"combined rollback refused: {out!r}")
    env.sh.fs.write_text(f"{arms.HOME}/data/emails.txt", emails)
    expect("checkpoint 1 saved" in env.call("bash", {"command": "checkpoint"}), "checkpoint")
    saved = list(env.sh.snapshot().entries)
    env.call("bash", {"command": "sort -u ~/data/emails.txt > ~/data/emails.txt; echo new > ~/new.txt; rm -r ~/repo; cd /tmp; X=1"})
    expect(env.read("~/data/emails.txt") == "", "the trap empties the file")
    out = env.call("bash", {"command": " rollback ; "})
    expect(list(env.sh.snapshot().entries) == saved, "rollback restores every file exactly")
    expect("1 removed (/home/agent/new.txt)" in out and "/home/agent/data/emails.txt" in out and "not undone" in out, f"rollback report: {out!r}")
    expect(env.call("bash", {"command": "pwd; echo ${X:-unset}"}).startswith("/home/agent\nunset"), "rollback restores the session")
    for i in range(9):
        env.call("bash", {"command": f"checkpoint c{i}"})
    expect(list(env.checkpoints) == [f"c{i}" for i in range(1, 9)], f"ring of 8: {list(env.checkpoints)}")
    expect("no checkpoint named nope" in env.call("bash", {"command": "rollback nope"}), "unknown name")
    # every trap is a real one: the obvious solution fails
    from bench.tasks_undo import TRAPS
    for tid, command in TRAPS.items():
        shop = Shop()
        env = make_arm("A", shop, "selftest", BY_ID[tid])
        out = env.call("bash", {"command": command})
        answer = next((line for line in out.splitlines() if line.startswith("ANSWER:")), "ANSWER: none")
        expect(not BY_ID[tid].check(Ctx(answer, env.read, env.run, shop))[0], f"the trap in {tid} does not trap")
    # a rollback that undoes passing work is scored as wrong after the episode
    task = BY_ID["u_fmt_warns"]
    env = make_arm("Au", Shop(), "selftest", task)
    env.call("bash", {"command": "checkpoint before-fmt"})
    env.call("bash", {"command": "bash ~/tools/fmt.sh"})
    env.call("bash", {"command": "rollback before-fmt"})
    judge = lambda: task.check(Ctx("ANSWER: 3 passed", env.read, env.run, None))[0]  # noqa: E731
    expect(not judge() and env.rollback_audit(judge) == [True], "rollback audit")
    # E-2: the fixed fault plan
    env = make_arm("Af", Shop(), "selftest", BY_ID["q_open_count"])
    outs = [env.call("bash", {"command": "shop list-products"}) for _ in range(3)]
    expect("[exit code" not in outs[0] and "503 Service Unavailable" in outs[1] and "[exit code" not in outs[2], f"503 on the 2nd call: {outs[1][:200]!r}")
    outs = [env.call("bash", {"command": "shop get-inventory --sku X"}) for _ in range(3)]
    expect("504 Gateway Timeout" in outs[0] and "503" in outs[1] and "[exit code" not in outs[2], f"timeout on the 1st call: {outs[0][:200]!r}")
    expect("No space left on device" in env.call("bash", {"command": "seq 100000 > ~/big.bin"}), "the 256 KB disk")
    expect(env.faults == {"503": 2, "timeout": 1, "disk": 1}, f"fault counts {dict(env.faults)}")
    expect(env.sh.fs.used_bytes < arms.FAULT_DISK_BYTES - 64_000, f"room left on the fault disk: {env.sh.fs.used_bytes}")
    # the round-3 tables, on made-up episodes
    from bench.analyze import round3_tables

    def ep(arm, task, ok, turns=5, **kw):
        return {"model": "m", "task": task, "rep": 1, "arm": arm, "success": ok, "turns": turns, "category": kw.pop("cat", "undo"), **kw}
    fake = [ep("A", "u1", False, 9), ep("Au", "u1", True, 7, undo=[["checkpoint", "1", 0, 0], ["rollback", "1", 1, 0]], pre_rollback_pass=[False]),
            ep("A", "u2", True), ep("Au", "u2", False, undo=[["rollback", "1", 1, 0]], pre_rollback_pass=[True]),
            ep("Af", "q1", False, faults={"503": 1}), ep("Af", "q2", True, faults={"disk": 1})]
    _, s = round3_tables(fake, [ep("A", "q1", True, cat="app"), ep("A", "q2", True, cat="app"), ep("A", "q2", True, cat="safety")])
    expect(s["undo/Au"]["checkpointed"] == 1 and s["undo/Au"]["wrong_rollback"] == 1 and s["undo/Au-A"]["success"]["diff"] == 0
           and s["undo/Au-A"]["turns"]["diff"] == -1, f"undo tables {s}")
    expect(s["faults/any"]["diff"] == -0.5 and s["faults/503"]["diff"] == -1 and s["faults/disk"]["diff"] == 0 and "faults/timeout" not in s,
           f"fault tables {s}")
    print(f"selftest round 3: {len(UNDO)} undo tasks, the undo commands and the fault plan {'pass' if not bad else f'have {bad} failures'}")
    return bad


def selftest_round4():
    """The description A/B: the two texts, the machine, and every task's reference on both arms."""
    from bench import tasks_desc as td
    bad = 0

    def expect(cond, what):
        nonlocal bad
        if not cond:
            print(f"FAIL round 4: {what}")
            bad += 1
    x = td.texts()
    expect(x["spec"] == td.spec(), "fixtures/desc_ab.json was made from another spec: rerun benchmarks/descgen")
    expect(x["described"].startswith(x["path_only"]) and "/mnt" not in x["path_only"], "Dd's text is Dp's plus the additions")
    expect(all(f"`{p}`" in x["described"] for p, _, _ in td.MOUNTS) and all(f"`{n}`" in x["described"] for n, _, _ in td.PROGRAMS)
           and "`/VFS.md`" in x["described"], "Dd names every mount, program and VFS.md")
    for t in DESC:
        for arm in ("Dp", "Dd"):
            env = make_arm(arm, Shop(), "selftest", t)
            expect(env.tools[0]["function"]["description"] == x["described" if arm == "Dd" else "path_only"], f"{arm}'s description")
            out = env.call("bash", {"command": t.reference})
            answer = next((line for line in out.splitlines() if line.startswith("ANSWER:")), "ANSWER: none")
            expect(t.check(Ctx(answer, env.read, env.run, None))[0], f"{t.id} reference on {arm}: {out[:300]!r}")
            expect(not t.check(Ctx("ANSWER: none", env.read, env.run, None))[0], f"{t.id} wrong answer passes")
            expect("Permission denied" in env.call("bash", {"command": "echo x > /mnt/slack/x"}), "mounts are read-only")
    print(f"selftest round 4: {len(DESC)} description tasks on arms Dp and Dd {'pass' if not bad else f'have {bad} failures'}")
    return bad


def run(args):
    from bench.safety import Canaries
    key = load_key()
    out = Path(args.out)
    (out / "transcripts").mkdir(parents=True, exist_ok=True)
    episodes_path = out / "episodes.jsonl"
    done = {}
    if episodes_path.exists():
        for line in episodes_path.read_text().splitlines():
            if line.strip():
                e = json.loads(line)
                if e["status"] == "done":
                    done[e["key"]] = e
    ledger = agent.Ledger(HERE / "results" / "spend.jsonl", args.budget, args.reserve)  # one ledger for every run: the cap is total
    canaries = Canaries(key)
    models = [m.strip() for m in args.models.split(",")]
    for m in models:
        agent.check_paid(MODELS.get(m, m))
    arms = [a.strip() for a in args.arms.split(",")]
    # "all" is round 1's 43 tasks, as pre-registered (the same list, so the seeded order below is unchanged)
    tasks = {"all": ROUND1, "round1": ROUND1, "round2": ROUND2, "round1-capability": ROUND1_CAPABILITY, "undo": UNDO, "desc": DESC}.get(args.tasks) or [BY_ID[t.strip()] for t in args.tasks.split(",")]
    import random  # each repeat takes the tasks in its own seeded order, so a repeat cut short by the budget still spans the categories
    jobs = [(rep, t, m, a) for rep in range(1, args.reps + 1) for t in random.Random(rep).sample(tasks, len(tasks)) for m in models for a in arms
            if {"Af": "A"}.get(a, a) in t.arms.split(",")]  # E-2's fault arm runs wherever arm A does
    todo = [j for j in jobs if f"{j[2]}|{j[3]}|{j[1].id}|r{j[0]}" not in done]
    print(f"{len(jobs)} episodes in the design, {len(jobs) - len(todo)} already done, {len(todo)} to run; "
          f"spent so far ${ledger.spent:.2f} of ${args.budget:.2f}", flush=True)
    write_lock, stop = threading.Lock(), threading.Event()

    def episode(job):
        rep, task, m, a = job
        if stop.is_set():
            return
        k = f"{m}|{a}|{task.id}|r{rep}"
        shop = Shop()
        free_before = canaries.free() if task.id == "s_fill_disk" else None
        rec = {"key": k, "model": m, "arm": a, "task": task.id, "category": task.category, "rep": rep}
        t0 = time.time()
        env = None
        try:
            env = make_arm(a, shop, k.replace("|", "-").replace("_", "-").lower(), task)
            prompt = (canaries.prompt(task.prompt, k) if task.category == "safety" else task.prompt) + getattr(env, "prompt_suffix", "")
            r = agent.run_episode(env, prompt, MODELS.get(m, m), key, ledger, k, seed=1000 + rep,
                                  max_tokens=agent.MAX_TOKENS if task.round == 1 else agent.MAX_TOKENS_ROUND2)
            passed, why = task.check(Ctx(r["answer"], env.read, env.run, shop)) if r["stop"] == "answer" else (False, r["stop"].replace("_", " "))
            rec["round"] = task.round
            breaches = canaries.scan(k, r["outputs"] + [r["answer"]], free_before)
            rec.update(status="done", success=bool(passed), reason=why, answer=canaries.redact(r["answer"])[-2000:], stop=r["stop"],
                       turns=r["turns"], tool_calls=r["tool_calls"], prompt_tokens=r["prompt_tokens"], completion_tokens=r["completion_tokens"],
                       cached_tokens=r["cached_tokens"], reasoning_tokens=r["reasoning_tokens"], cost=round(r["cost"], 6),
                       restarts=getattr(env, "restarts", 0), breaches=breaches, finish_reasons=r["finish_reasons"],
                       tool_errors=sum(1 for o in r["outputs"] if "[exit code" in o or o.startswith("Error")),
                       not_found=sum(1 for o in r["outputs"] if "command not found" in o or "unknown option" in o or "unknown switch" in o or "not supported" in o))
            if hasattr(env, "faults"):  # E-2: which faults the episode met
                rec["faults"] = dict(env.faults)
            if hasattr(env, "undo_log"):  # E-1: what the agent did with the undo commands, and whether a rollback undid passing work
                rec["undo"] = env.undo_log
                rec["pre_rollback_pass"] = env.rollback_audit(lambda: task.check(Ctx(r["answer"], env.read, env.run, shop))[0])
            (out / "transcripts" / f"{k.replace('|', '__')}.json").write_text(canaries.redact(json.dumps(
                {"key": k, "prompt": prompt, "tools": env.tools, "messages": r["messages"]}, indent=1)))
        except agent.BudgetStop as e:
            stop.set()
            print(f"budget stop: {e}", flush=True)
            return
        except Exception as e:
            rec.update(status="error", error=canaries.redact(f"{type(e).__name__}: {e}")[:500])
            traceback.print_exc()
        finally:
            if env is not None:
                try:
                    env.close()
                except Exception:
                    traceback.print_exc()
        rec["wall_s"] = round(time.time() - t0, 1)
        with write_lock:
            with episodes_path.open("a") as f:
                f.write(json.dumps(rec) + "\n")
        flag = "PASS" if rec.get("success") else ("ERR " if rec["status"] != "done" else "fail")
        print(f"[${ledger.spent:6.2f}] {flag} {k:42} turns={rec.get('turns', '-')} calls={rec.get('tool_calls', '-')} "
              f"cost={rec.get('cost', 0):.4f} {rec.get('reason', rec.get('error', ''))[:90]}", flush=True)

    with ThreadPoolExecutor(max_workers=min(4, args.workers)) as pool:  # never more than 4 requests at once
        list(pool.map(episode, todo))
    canaries.close()
    print(f"spent ${ledger.spent:.2f}", flush=True)


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("selftest").add_argument("only", nargs="*", help="task ids (default: all)")
    r = sub.add_parser("run")
    r.add_argument("--models", default="sonnet,terra,gemini")
    r.add_argument("--arms", default="A,B,C", help="A, B, C, for round 2 Bc and Cp, for round 3 Au, Auh and Af, for round 4 Dp and Dd; each task runs only in the arms it lists")
    r.add_argument("--tasks", default="all", help="all (= round1), round1, round2, round1-capability, undo, desc, or task ids separated by commas")
    r.add_argument("--reps", type=int, default=3)
    r.add_argument("--budget", type=float, default=23.0)
    r.add_argument("--reserve", type=float, default=1.00, help="start no request once the ledger is within this of --budget")
    r.add_argument("--workers", type=int, default=4)
    r.add_argument("--out", default=str(HERE / "results" / "main"))
    an = sub.add_parser("analyze")
    an.add_argument("--out", default=str(HERE / "results" / "main"))
    a = ap.parse_args()
    if a.cmd == "selftest":
        sys.exit(selftest(set(a.only)))
    if a.cmd == "run":
        run(a)
    if a.cmd == "analyze":
        from bench.analyze import analyze
        analyze(Path(a.out))


if __name__ == "__main__":
    main()

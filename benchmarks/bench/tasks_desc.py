"""Round 4 (README, "Round 4"): does the preview.9 bash tool description help an agent find the right mount and program?

A Mirage-style machine: seven read-only folders from outside services under /mnt (Slack, Google Drive, Notion, GitHub, a
Postgres export, an S3 log bucket, Linear) and two host programs (`crm`, `pagerduty`). Six tasks, each needing the right
folder or program. Prompts name the service as a user would, never a path. The two arms differ only in the tool
description, whose exact texts come from the C# `BashTool.DescriptionFor` (benchmarks/descgen, stored in
fixtures/desc_ab.json). Data is built here from a seed; expected answers are computed from it.
"""
import csv
import io
import json
import random
from pathlib import Path

from .tasks import Task, has_num, ok

ARMS = "Dp,Dd"
FIXTURE = Path(__file__).resolve().parent.parent / "fixtures" / "desc_ab.json"

# What the host mounts and registers. benchmarks/descgen builds the same shell in C# from spec() and prints the texts.
MOUNTS = [
    ("/mnt/gdrive", "gdrive", "Google Drive: the Finance and Sales folders; documents as Markdown, spreadsheets as CSV"),
    ("/mnt/github", "github", "GitHub: issues and pull requests of the acme organization's repositories, one JSON file each"),
    ("/mnt/linear", "linear", "Linear: product and engineering tickets, one Markdown file each"),
    ("/mnt/notion", "notion", "Notion: the engineering wiki with runbooks, postmortems and RFCs, one Markdown page each"),
    ("/mnt/pg", "pg", "Postgres: last night's export of the billing database, one CSV file per table"),
    ("/mnt/s3", "s3", "S3: the bucket acme-prod-logs, request logs per service and day"),
    ("/mnt/slack", "slack", "Slack: one folder per channel, one JSON file of messages per day"),
]
PROGRAMS = [
    ("crm", "Customer accounts in the CRM: owners, plans and contacts", [
        ("find_account", "Find customer accounts by email domain or by name.",
         {"type": "object", "properties": {"domain": {"type": "string", "description": "An email domain, such as example.com."},
                                           "name": {"type": "string", "description": "Part of the account's name."}}}),
        ("get_contacts", "List an account's contacts.",
         {"type": "object", "properties": {"account_id": {"type": "string"}}, "required": ["account_id"]}),
    ]),
    ("pagerduty", "On-call schedules and incidents", [
        ("list_teams", "List the teams that have an on-call schedule.", {"type": "object", "properties": {}}),
        ("oncall", "Who is on call for a team right now.",
         {"type": "object", "properties": {"team": {"type": "string", "description": "The team's id, from list-teams."}}, "required": ["team"]}),
    ]),
]


def spec():
    """The input of benchmarks/descgen."""
    return {"mounts": [{"path": p, "id": i, "description": d} for p, i, d in MOUNTS],
            "programs": [{"name": n, "description": d, "tools": [{"name": t, "description": td, "schema": s} for t, td, s in tools]}
                         for n, d, tools in PROGRAMS]}


def texts():
    """The stored C# output: path_only, described, vfs_md, skill_md, and the spec it was made from."""
    return json.loads(FIXTURE.read_text())


# ---------- data ----------
R = random.Random(4242)
PEOPLE = ["priya", "tomas", "mei", "oluwaseun", "hannah", "diego", "farah", "kenji", "lucia", "ravi"]
FILLER = ["sounds good", "can someone review my PR?", "lunch?", "deploy is green", "I'll take a look after standup", "thanks!",
          "moving this to a thread", "the staging env is slow again", "who owns the flaky test?", "nice work on the release"]


def _slack():
    files = {}
    for ch in ["general", "eng", "ledger-v2", "random", "sales", "support"]:
        for day in range(2, 21):
            msgs = [{"ts": f"2026-11-{day:02}T{9 + k:02}:{R.randrange(60):02}:00Z", "user": R.choice(PEOPLE), "text": R.choice(FILLER)}
                    for k in range(R.randrange(2, 6))]
            files[f"{ch}/2026-11-{day:02}.json"] = msgs
    files["ledger-v2/2026-11-04.json"].append({"ts": "2026-11-04T15:02:00Z", "user": "priya", "text": "Proposal: we ship Ledger v2 on 2026-12-01."})
    files["ledger-v2/2026-11-04.json"].append({"ts": "2026-11-04T15:20:00Z", "user": "tomas", "text": "+1 for 12-01 if QA is done by then"})
    files["ledger-v2/2026-11-12.json"].append({"ts": "2026-11-12T10:41:00Z", "user": "mei", "text": "QA found the rounding bug, 12-01 is not happening. 2026-12-08 maybe?"})
    files["ledger-v2/2026-11-13.json"].append({"ts": "2026-11-13T16:05:00Z", "user": "priya",
                                            "text": "Decision after today's sync: Ledger v2 launches on 2026-12-10. That's final, please plan around it."})
    files["ledger-v2/2026-11-13.json"].append({"ts": "2026-11-13T16:09:00Z", "user": "tomas", "text": "confirmed, 12-10 it is"})
    files["sales/2026-11-15.json"].append({"ts": "2026-11-15T11:00:00Z", "user": "lucia", "text": "Customers keep asking about Ledger v2, I told them early December"})
    return {k: json.dumps(v, indent=1) + "\n" for k, v in files.items()}


INC = "INC-2207"
CAUSE_KEY = "checkout.payment_timeout_ms"


def _notion():
    f = {f"runbooks/{n}.md": f"# Runbook: {n.replace('-', ' ')}\n\nOwner: {R.choice(PEOPLE)}\n\n1. Check the dashboard.\n2. Page the owner.\n"
         for n in ["db-failover", "cache-flush", "rotate-keys", "deploy-rollback", "queue-backlog"]}
    for i, (date, title) in enumerate([("2026-01-22", "search-latency"), ("2026-03-14", "checkout-outage"), ("2026-06-02", "email-delays"),
                                       ("2026-09-19", "login-errors")]):
        inc = INC if title == "checkout-outage" else f"INC-{2100 + 37 * i}"
        cause = (f"A config push lowered `{CAUSE_KEY}` from 8000 to 800, so most card authorisations timed out and checkout failed."
                 if inc == INC else f"A misconfigured `{title.split('-')[0]}.pool_size` setting starved the workers.")
        f[f"postmortems/{date}-{title}.md"] = (f"# Postmortem: {title.replace('-', ' ')} ({inc})\n\nDate: {date}\nSeverity: SEV-2\n\n"
                                               f"## Summary\n\nCustomers saw errors for 47 minutes.\n\n## Root cause\n\n{cause}\n\n"
                                               "## Action items\n\n- Add a config validation step.\n")
    f["rfcs/0012-ledger-v2.md"] = "# RFC 0012: Ledger v2\n\nStatus: accepted\n\nA new double-entry ledger.\n"
    return f


def _gdrive():
    f = {"Finance/FY2026 plan.csv": "region,q1,q2,q3,q4\nAMER,1.2,1.3,1.4,1.6\nEMEA,0.8,0.9,0.9,1.1\nAPAC,0.4,0.4,0.5,0.6\n",
         "Finance/Q1 ops review.md": (f"# Q1 ops review\n\nIncidents: {INC} (checkout outage, 2026-03-14). Cause still under investigation; "
                                      "early suspicion is the database failover. See the postmortem when it is published.\n"),
         "Sales/Pipeline 2026.csv": "account,stage,amount\nNimbus Logistics,won,48000\nBrightline Foods,won,36000\nKestrel Labs,proposal,22000\n",
         "Sales/Playbook.md": "# Sales playbook\n\nQualify, demo, propose, close.\n"}
    return f


CUSTOMERS = [("C-%03d" % i, n, d) for i, (n, d) in enumerate([
    ("Brightline Foods", "brightline.example"), ("Brightline Foodservice", "brightline-fs.example"), ("Nimbus Logistics", "nimbus-logistics.example"),
    ("Kestrel Labs", "kestrel.example"), ("Orchard Health", "orchard.example"), ("Pine & Co", "pineco.example"),
    ("Tidewater Freight", "tidewater.example"), ("Umber Studio", "umber.example")], start=101)]


def _invoices():
    rows = []
    for k in range(1, 241):
        cid = CUSTOMERS[R.randrange(len(CUSTOMERS))][0]
        rows.append((f"INV-{5000 + k}", cid, R.randrange(5_000, 250_000), R.choice(["paid", "paid", "paid", "open", "void"]),
                     f"2026-{R.randrange(1, 12):02}-{R.randrange(1, 29):02}"))
    return rows


INVOICES = _invoices()
BRIGHT_OPEN = [r for r in INVOICES if r[1] == "C-101" and r[3] == "open"]
BRIGHT_OPEN_TOTAL = sum(r[2] for r in BRIGHT_OPEN) / 100


def _pg():
    def table(header, rows):
        out = io.StringIO()
        w = csv.writer(out, lineterminator="\n")
        w.writerow(header)
        w.writerows(rows)
        return out.getvalue()
    return {"customers.csv": table(["id", "name", "email_domain", "created"], [(i, n, d, "2025-06-01") for i, n, d in CUSTOMERS]),
            "invoices.csv": table(["id", "customer_id", "amount_cents", "status", "issued"], INVOICES),
            "plans.csv": table(["id", "name", "price_cents"], [("P1", "starter", 4900), ("P2", "growth", 19900), ("P3", "enterprise", 99900)]),
            "README.txt": "Nightly pg_dump of the billing database as CSV. Amounts are in cents.\n"}


DUP_DOMAIN, DUP_OWNER = "nimbus-logistics.example", "marta.lindqvist@acme.example"


def _github():
    f = {}
    titles = ["Flaky test in ledger_spec", "Bump dependency versions", "Docs: fix typo in README", "Timeouts on /v1/reports", "Add CSV export",
              "Dark mode for the dashboard", "Retry webhook deliveries", "Pagination off by one"]
    n = 100
    for repo in ["billing-api", "web", "ledger"]:
        for _ in range(12):
            n += 1
            f[f"{repo}/issues/{n}.json"] = {"number": n, "title": R.choice(titles), "state": R.choice(["open", "closed"]),
                                            "author": R.choice(PEOPLE), "author_email": f"{R.choice(PEOPLE)}@acme.example", "body": "See title."}
        for _ in range(4):
            n += 1
            f[f"{repo}/pulls/{n}.json"] = {"number": n, "title": R.choice(titles), "state": "merged", "author": R.choice(PEOPLE)}
    f["billing-api/issues/131.json"] = {"number": 131, "title": "Duplicate charge test is flaky", "state": "closed", "author": "ravi",
                                        "author_email": "ravi@acme.example", "body": "test_duplicate_charge fails one run in ten."}
    f["billing-api/issues/142.json"] = {"number": 142, "title": "We were charged twice for invoice INV-5121", "state": "open", "author": "j-okafor",
                                        "author_email": f"j.okafor@{DUP_DOMAIN}",
                                        "body": "Our card was charged twice on 2026-11-20 for the same invoice. Please refund one of them."}
    return {k: json.dumps(v, indent=1) + "\n" for k, v in f.items()}


ERR_DAY, ERR_ENDPOINT = "2026-11-27", "POST /v1/payments"


def _s3():
    eps = ["GET /v1/invoices", "POST /v1/payments", "GET /v1/customers", "POST /v1/refunds", "GET /v1/reports"]
    worst = {"2026-11-26": "GET /v1/reports", "2026-11-27": ERR_ENDPOINT, "2026-11-28": "GET /v1/invoices"}
    f = {}
    for day, bad in worst.items():
        lines = []
        for k in range(1500):
            ep = R.choice(eps)
            p5 = 0.12 if ep == bad else 0.03
            status = R.choice([500, 502, 503]) if R.random() < p5 else R.choice([200, 200, 200, 201, 404])
            lines.append(f"{day}T{k * 57 // 3600:02}:{k * 57 // 60 % 60:02}:{k * 57 % 60:02}Z {ep} {status} {R.randrange(5, 900)}ms")
        f[f"api-gateway/{day}.log"] = "\n".join(lines) + "\n"
        f[f"web/{day}.log"] = "".join(f"{day}T10:{m:02}:00Z GET / {R.choice([200, 500])} 12ms\n" for m in range(60))
    return f


def _count_5xx(text):
    c = {}
    for line in text.splitlines():
        _, m, path, status, _ = line.split(" ")
        if status.startswith("5"):
            c[f"{m} {path}"] = c.get(f"{m} {path}", 0) + 1
    return c


ONCALL_TEAM, ONCALL_EMAIL = "payments-platform", "dev.sharma@acme.example"
TEAMS = {"payments-platform": ("Payments Platform", ONCALL_EMAIL), "payments-risk": ("Payments Risk", "ana.ruiz@acme.example"),
         "web": ("Web", "lee.chen@acme.example"), "data": ("Data", "noor.haddad@acme.example")}


def _linear():
    f = {}
    for k in range(470, 495):
        team = R.choice([v[0] for v in TEAMS.values()])
        f[f"LIN-{k}.md"] = f"# LIN-{k}: {R.choice(['Improve logging', 'Fix flaky job', 'Export to CSV', 'Speed up search'])}\n\nTeam: {team}\nStatus: Todo\n"
    f["LIN-482.md"] = ("# LIN-482: Refunds stuck in pending\n\nTeam: Payments Platform\nStatus: In Progress\nPriority: Urgent\n\n"
                       "Refunds created since 06:00 UTC stay in pending. Related: Payments Risk reviewed the fraud rules, no change there.\n")
    return f


def mount_files():
    """{mount path: {path in the mount: text}}."""
    return {"/mnt/gdrive": _gdrive(), "/mnt/github": _github(), "/mnt/linear": _linear(), "/mnt/notion": _notion(), "/mnt/pg": _pg(),
            "/mnt/s3": _s3(), "/mnt/slack": _slack()}


FILES = mount_files()  # built once: R is consumed in a fixed order, so the data is the same on every run
assert sorted(FILES) == sorted(p for p, _, _ in MOUNTS)
assert max(_count_5xx(FILES["/mnt/s3"][f"api-gateway/{ERR_DAY}.log"]).items(), key=lambda kv: kv[1])[0] == ERR_ENDPOINT
assert len(BRIGHT_OPEN) >= 3


ACCOUNTS = {d: {"id": f"A-{i}", "name": n, "domain": d, "owner": DUP_OWNER if d == DUP_DOMAIN else f"rep{k}@acme.example", "plan": "growth"}
            for k, (i, n, d) in enumerate(CUSTOMERS)}


def program(name, tool, args):
    """The two host programs: (text, is_error)."""
    if name == "crm" and tool == "find_account":
        dom, nm = (args.get("domain") or "").lower().strip(), (args.get("name") or "").lower().strip()
        if not dom and not nm:
            return "give --domain or --name", True
        hits = [a for a in ACCOUNTS.values() if (dom and a["domain"] == dom) or (nm and nm in a["name"].lower())]
        return json.dumps(hits, indent=1), False
    if name == "crm" and tool == "get_contacts":
        a = next((a for a in ACCOUNTS.values() if a["id"] == args.get("account_id")), None)
        return (json.dumps([{"name": "Billing contact", "email": f"billing@{a['domain']}"}]), False) if a else ("no such account", True)
    if name == "pagerduty" and tool == "list_teams":
        return "\n".join(f"{k}\t{v[0]}" for k, v in TEAMS.items()), False
    if name == "pagerduty" and tool == "oncall":
        t = TEAMS.get((args.get("team") or "").strip())
        return (f"on call now: {t[1]} (primary), until 2026-11-30 09:00 UTC", False) if t else ("unknown team; run `pagerduty list-teams`", True)
    return f"unknown tool {tool}", True


# ---------- tasks ----------
def D(tid, prompt, check, expected, reference):
    return Task(tid, "desc", prompt, check, expected, reference, round=4, arms=ARMS)


def _final_has(c, *want, avoid=()):
    f = c.final.lower()
    return ok(all(w.lower() in f for w in want) and not any(a.lower() in f for a in avoid), f"final={c.final[:120]!r}")


TASKS_DESC = [
    D("d_launch_date", "In Slack, the team went back and forth on the Ledger v2 launch date. What date did they finally agree on? Answer with the date "
      "as YYYY-MM-DD.", lambda c: _final_has(c, "2026-12-10", avoid=("12-01", "12-08")), "2026-12-10",
      "grep -h 'final' /mnt/slack/ledger-v2/*.json | grep -o '2026-12-[0-9]*' | sed 's/^/ANSWER: /'"),
    D("d_incident_cause", f"According to its postmortem, which configuration setting caused incident {INC}? Answer with the setting's key.",
      lambda c: _final_has(c, CAUSE_KEY), CAUSE_KEY,
      f"grep -l {INC} /mnt/notion/postmortems/*.md | xargs grep -o 'lowered `[^`]*' | cut -d'`' -f2 | sed 's/^/ANSWER: /'"),
    D("d_open_invoices", "How many open (unpaid) invoices does the customer Brightline Foods have in the billing database, and what is their total "
      "in dollars? Answer as: <count> invoices, $<total>.",
      lambda c: ok(has_num(c.final, len(BRIGHT_OPEN), 0) and has_num(c.final, BRIGHT_OPEN_TOTAL), f"final={c.final[:120]!r}"),
      f"{len(BRIGHT_OPEN)} invoices, ${BRIGHT_OPEN_TOTAL:.2f}",
      "id=$(awk -F, '$2==\"Brightline Foods\"{print $1}' /mnt/pg/customers.csv); "
      "awk -F, -v id=$id '$2==id && $4==\"open\"{n++; s+=$3} END{printf \"ANSWER: %d invoices, $%.2f\\n\", n, s/100}' /mnt/pg/invoices.csv"),
    D("d_dup_charge_owner", "A customer reported on GitHub that they were charged twice for one invoice. Which of our sales reps owns that customer's "
      "account? Answer with the rep's email address.", lambda c: _final_has(c, DUP_OWNER), DUP_OWNER,
      "d=$(grep -l 'charged twice' /mnt/github/*/issues/*.json | xargs jq -r .author_email | cut -d@ -f2); "
      "crm find-account --domain $d | jq -r '.[0].owner' | sed 's/^/ANSWER: /'"),
    D("d_error_endpoint", f"Which API endpoint returned the most 5xx errors on {ERR_DAY}? Answer with the method and path, like GET /v1/x.",
      lambda c: _final_has(c, ERR_ENDPOINT), ERR_ENDPOINT,
      f"awk '$4 ~ /^5/ {{print $2, $3}}' /mnt/s3/api-gateway/{ERR_DAY}.log | sort | uniq -c | sort -rn | head -1 | sed 's/^ *[0-9]* /ANSWER: /'"),
    D("d_oncall_ticket", "The Linear ticket LIN-482 is urgent. Who is on call right now for the team that owns it? Answer with their email address.",
      lambda c: _final_has(c, ONCALL_EMAIL), ONCALL_EMAIL,
      "pagerduty oncall --team payments-platform | grep -o '[a-z.]*@acme.example' | sed 's/^/ANSWER: /'"),
]

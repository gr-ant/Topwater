"""Docs against the spec: every command and option the docs name in a code span exists in spec/commands.

python3 tools/spec-gen/test_docs.py   (test_gen.py runs it too, so the CI spec job covers it)

Scans the inline code spans of README.md and docs/**/*.md. A span such as `grep -P` or `sort -k` is read as a shell
command line: a word at the start of a command (after `|`, `&&`, `;`) that is a spec command has its options checked
against that command's `options` (and its subcommands'); a word that is a well-known Linux program Topwater does not
have (COMMON_PROGRAMS, below) is reported as a missing command. Fenced blocks are not read: they are examples with
host programs. A span that is deliberately about something else goes in IGNORE_SPANS, a program the docs rightly
mention (a host tool, or "not available here") in HOST_PROGRAMS.
"""
import re
import shlex
import unittest

import gen

SHELL, COMMANDS = gen.load()
BY_NAME = {c["name"]: c for c in COMMANDS}

# programs the docs mention that are not Topwater commands on purpose: host tools, other products
HOST_PROGRAMS = {"docker", "dotnet", "git-lfs", "make", "ssh", "scp", "rsync", "vim", "nano", "emacs", "man", "top", "htop",
                 "nc", "ping", "lsof", "strace", "gcc", "node", "npm", "pip", "perl", "ruby", "systemctl", "service",
                 "crontab", "bwrap", "pwsh", "powershell", "xz", "bzip2", "7z", "pgrep", "pkill", "nohup"}
# well-known Linux programs: a span that starts with one of these and is not a spec command or a host program is drift
COMMON_PROGRAMS = {"awk", "basename", "cal", "chmod", "chown", "cksum", "cmp", "cp", "cut", "dd", "df", "diff", "dirname",
                   "du", "expand", "expr", "factor", "find", "fmt", "fold", "grep", "head", "hexdump", "install", "join",
                   "link", "ln", "ls", "md5sum", "mkdir", "mkfifo", "mv", "nl", "numfmt", "od", "paste", "pr", "printf",
                   "readlink", "realpath", "rm", "rmdir", "sed", "shuf", "sleep", "sort", "split", "stat", "sum", "tac",
                   "tail", "tar", "tee", "touch", "tr", "tree", "truncate", "tsort", "uniq", "unexpand", "wc", "xargs",
                   "yes", "zcat", "lsof", "pgrep", "pkill", "watch", "uniq", "rev", "column", "comm", "csplit", "ed",
                   "ex", "fgrep", "egrep", "gawk", "mawk", "nawk", "patch", "strings", "sync", "tput", "type", "whereis",
                   "who", "w", "last", "lscpu", "lsblk", "ifconfig", "ip", "netstat", "ss", "dig", "nslookup", "host",
                   "wget", "curl", "unzip", "zip", "gzip", "gunzip", "bzip2", "xz", "base64", "base32", "sha1sum",
                   "sha256sum", "sha512sum", "b2sum", "shasum", "jq", "yq", "less", "more", "nice", "renice", "chroot",
                   "tty", "stty", "env", "printenv", "locale", "iconv", "file", "cat", "echo", "pwd", "id", "uname",
                   "date", "seq", "tsort", "timeout", "time", "kill", "ps", "sleep", "bc", "dc", "which", "whoami"}
# exact spans to skip (the docs show them as non-examples or as another program's syntax)
IGNORE_SPANS = set()

SPAN = re.compile(r"(?<!`)`([^`\n]+)`(?!`)")
SEPARATORS = {"|", "||", "&&", ";", "&", "(", ")", "{", "}", "!", "$(", "then", "do", "else"}


def spec_options(spec):
    """The (shorts that take a value, shorts, longs) every option of the command and its subcommands accepts."""
    takes, shorts, longs = set(), set(), set()
    for source in [spec] + list(spec.get("subcommands", {}).values()):
        for o in source.get("options", []):
            if "short" in o:
                shorts.add(o["short"])
                if "arg" in o:
                    takes.add(o["short"])
            longs.update(o.get("long", []))
    return takes, shorts, longs


def doc_files():
    root = gen.ROOT
    return [root / "README.md"] + sorted((root / "docs").rglob("*.md"))


def spans(path):
    """(line number, code span text) for every inline code span outside fenced blocks."""
    fenced = False
    for n, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        if line.lstrip().startswith(("```", "~~~")):
            fenced = not fenced
            continue
        if not fenced:
            for m in SPAN.finditer(line):
                yield n, m.group(1)


def problems(span):
    """What is wrong with one span, as a list of messages: unknown options of a spec command, or a missing command."""
    if span in IGNORE_SPANS:
        return []
    try:
        words = shlex.split(span.removeprefix("$ "))
    except ValueError:
        words = span.removeprefix("$ ").split()
    out, i = [], 0
    while i < len(words):
        name = words[i]
        # a command word starts the span or follows a separator
        if i == 0 or words[i - 1] in SEPARATORS:
            j = i + 1
            while j < len(words) and words[j] not in SEPARATORS:
                j += 1
            args = words[i + 1:j]
            if name in BY_NAME:
                if BY_NAME[name]["parser"] == "args":  # a custom parser's `options` is only documentation, often partial
                    out += option_problems(name, args)
            elif name in COMMON_PROGRAMS and name not in HOST_PROGRAMS and len(words) > 1:
                out.append(f"command {name} is not in spec/commands")
        i += 1
    return out


def option_problems(name, args):
    takes, shorts, longs = spec_options(BY_NAME[name])
    out, standard = [], {"help", "version"}
    for a in args:
        if a == "--":
            break
        if a.startswith("--"):
            long = a[2:].split("=")[0]
            if long and long not in longs | standard and not re.fullmatch(r"[A-Z<\[.].*|.*[<>\[\]].*", long):
                out.append(f"{name}: option --{long} is not in the spec")
        elif re.fullmatch(r"-[A-Za-z]+", a):
            for k, c in enumerate(a[1:]):
                if c not in shorts:
                    out.append(f"{name}: option -{c} is not in the spec")
                if c in takes:
                    break
    return out


def program_table_names():
    """The commands named in docs/machine.md's 'Built-in programs' table (the group rows), without their option lists."""
    text = (gen.ROOT / "docs" / "machine.md").read_text(encoding="utf-8")
    section = text[text.index("## Built-in programs"):]
    section = section[:section.index("\n## ", 5)]
    rows = [l for l in section.splitlines() if l.startswith("| ")][2:9]
    return [n for row in rows for n in SPAN.findall(re.sub(r"\([^)]*\)", "", row.split("|")[2]))]


class DocsMatchSpec(unittest.TestCase):
    def test_commands_and_options_named_in_docs_exist(self):
        found = []
        for path in doc_files():
            for line, span in spans(path):
                found += [f"{path.relative_to(gen.ROOT)}:{line}: `{span}`: {p}" for p in problems(span)]
        self.assertEqual(found, [], "\n" + "\n".join(found))

    def test_builtin_programs_table_names_only_spec_commands(self):
        for name in program_table_names():
            with self.subTest(command=name):
                self.assertIn(name, BY_NAME)

    def test_machine_page_mentions_every_command(self):
        """docs/machine.md is the list of what the machine has; an opt-in command (enabledBy) has its own page."""
        mentioned = {w for _, span in spans(gen.ROOT / "docs" / "machine.md") for w in re.split(r"[\s/|]+", span)}
        missing = sorted(n for n, c in BY_NAME.items() if "enabledBy" not in c and n not in mentioned)
        self.assertEqual(missing, [], "commands in spec/commands that docs/machine.md never names in a code span")

    def test_checker_catches_drift(self):
        self.assertEqual(problems("grep -P"), [])
        self.assertEqual(problems("grep -J pat f"), ["grep: option -J is not in the spec"])
        self.assertEqual(problems("ls | sort --nope"), ["sort: option --nope is not in the spec"])
        self.assertEqual(problems("sort -k 2"), [])
        self.assertEqual(problems("lsof -i"), [])                    # a host program
        self.assertEqual(problems("shuf -n 3 f"), ["command shuf is not in spec/commands"])


if __name__ == "__main__":
    unittest.main()

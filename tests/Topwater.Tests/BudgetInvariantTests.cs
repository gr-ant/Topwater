// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit.Abstractions;

namespace Topwater.Tests;

/// <summary>
/// The budget invariant (decision 074): every command, given hostile input under tiny limits, ends within its call limit
/// with a result (a limit message, an error or success) and never grows the heap or crashes the process. Reviews kept
/// finding single paths that charged no memory, checked no deadline or bounded no recursion; this runs every command
/// against the same hostile inputs so a new command or a new path is covered without anyone writing a test for it.
/// </summary>
[Collection(nameof(BudgetProbe))] // the fuzzer's children would compete for the same cores
public class BudgetInvariantTests(ITestOutputHelper output)
{
    private const double OptInSeconds = 3; // python3, sqlite3 and pwsh start an interpreter first

    // "(((...1)))", 20,000 deep, built by the shell so the script itself stays short.
    private static string Deep(string open, string inner, string close, int n = 20_000) =>
        $"\"$(printf '{open}%.0s' {{1..{n}}}){inner}$(printf '{close}%.0s' {{1..{n}}})\"";

    private const string Kb = "x=$(printf %01000d 0); ";
    private const string Loop = "ln -s / /tmp/l; ";

    /// <summary>
    /// The inputs every command gets, with {c} standing for the command's name. /data/big is 10 MB and /data/f 1 MB, both
    /// lines of 25 a's, written by the host past the agent's 1 MB disk; the machine has no <(yes), so <(yes) stands in for it.
    /// </summary>
    internal static readonly (string Kind, string Template)[] Generic =
    [
        ("arg", "{c} \"$(printf %060000d 0)\""),                    // one argument just under the string limit
        ("args", "{c} $(printf 'a%.0s ' {1..30000})"),              // 30,000 arguments
        ("file", "{c} /data/big"),                                  // a file ten times the string limit
        ("files", "{c} $(printf '/data/f %.0s' {1..400})"),         // the same 1 MB file 400 times: past the heap cap if held
        ("stdin", "{c} < /data/big"),
        ("pipe", "cat /data/big | {c}"),
        ("yes", "yes | {c}"),                                       // input that never ends
        ("nest", "{c} " + Deep("(", "a", ")")),                     // an argument nested 20,000 deep
    ];

    /// <summary>
    /// Each command's own hostile inputs, past the generic ones: catastrophic patterns, deep nesting in its own syntax,
    /// amplification, unbounded growth and recursion. Every command the shell knows must have an entry, even an empty one,
    /// so a new command fails <see cref="EveryCommandHasHostileInputs"/> until someone thinks about how to attack it.
    /// </summary>
    internal static readonly Dictionary<string, string[]> Specific = new(StringComparer.Ordinal)
    {
        ["alias"] = [Kb + "for i in {1..50000}; do alias a$i=$x; done", "alias a='b'; alias b='a'; a", "alias a='a a a a a a a a'; eval a"],
        ["apt"] = [],
        ["apt-cache"] = [],
        ["apt-get"] = [],
        ["awk"] =
        [
            "awk 'BEGIN { while (1) s = s \"aaaaaaaa\" }'",
            "awk 'BEGIN { printf \"%*d\", 1e9, 1 }'",
            "awk 'BEGIN { x = sprintf(\"%1000000000d\", 1) }'",
            "awk 'function f(n) { return f(n + 1) } BEGIN { f(1) }'",
            "awk 'BEGIN { for (i = 0; ; i++) a[i] = i }'",
            "awk \"BEGIN { print " + Deep("(", "1", ")") + " }\"",
            "awk '/(a|aa)+$/' /data/big",
            "awk '{ s = s $0 } END { print length(s) }' /data/big",
        ],
        ["base64"] = ["base64 -d /data/big", "base64 <(yes)"],
        ["basename"] = [],
        ["bash"] = ["bash -c " + Deep("( ", ":", " )"), "bash /data/big", "bash -c 'f() { f; }; f'", "echo 'bash ./s' > s; bash ./s"],
        ["bc"] =
        [
            "echo '2^99999999' | bc",
            "echo 'define f(x) { return f(x+1); }; f(1)' | bc",
            "echo " + Deep("(", "1", ")") + " | bc",
            "echo 'scale=99999; sqrt(2)' | bc",
            "echo 'while (1) a[i++] = i' | bc",
        ],
        ["["] = ["[ " + Deep("( ", "a", " )", 5000)[1..^1] + " ]", "[ $(printf '! %.0s' {1..20000}) a ]"],
        ["break"] = ["break 999999999999"],
        ["builtin"] = [],
        ["cat"] = ["cat <(yes)", "cat - - - - - - - - < /data/big"],
        ["cd"] = ["cd $(printf 'a/%.0s' {1..20000})", "mkdir -p a && cd a && ln -s . b && cd $(printf 'b/%.0s' {1..20000})"],
        ["chgrp"] = ["chgrp -R agent /"],
        ["chmod"] = ["chmod -R 777 /", Loop + "chmod -RL 777 /tmp/l"],
        ["chown"] = ["chown -R agent /"],
        ["clear"] = [],
        ["cmp"] = ["cmp <(yes) <(yes)", "cmp -l /data/big /data/f"],
        [":"] = [],
        ["column"] = ["column -t /data/big", "column -t <(yes)"],
        ["command"] = ["$(printf 'command %.0s' {1..20000}) :"],
        ["comm"] = ["comm /data/f /data/f", "comm <(yes) <(yes)"],
        ["continue"] = ["continue 999999999999"],
        ["cp"] = ["cp -r /tmp /tmp/w/x", "mkdir d && cp -r d d/e", Loop + "cp -rL /tmp/l /tmp/x"],
        ["curl"] = ["curl http://example.com/"],
        ["cut"] = ["cut -c 1-999999999 /data/big", "cut -d a -f 1-999999999 <(yes)"],
        ["date"] = ["date +\"$(printf '%%c%.0s' {1..20000})\"", "date -d \"$(printf %060000d 0)\""],
        ["declare"] = [Kb + "for i in {1..50000}; do declare v$i=$x; done", "declare -A a; " + Kb + "for i in {1..50000}; do a[$i]=$x; done", "declare -a a=(a); for i in {1..40}; do a=(\"${a[@]}\" \"${a[@]}\"); done"],
        ["df"] = [],
        ["diff"] = ["diff /data/big /data/f", "diff /data/f <(rev /data/f)", "diff <(yes) <(yes)"],
        ["dirname"] = [],
        ["dirs"] = ["for i in {1..100000}; do pushd / > /dev/null; done; dirs | wc -c"],
        ["disown"] = ["for i in {1..10000}; do sleep 100 & done; disown -a"],
        ["."] = ["echo '. ./s' > s; . ./s", ". /data/big"],
        ["dpkg"] = [],
        ["du"] = ["du -a /", Loop + "du -L /tmp/l"],
        ["echo"] = ["echo {1..10000000}", "echo -e \"$(printf '\\\\x41%.0s' {1..15000})\""],
        ["egrep"] = ["egrep '(a|aa)+$' /data/big", "egrep " + Deep("(", "a", ")") + " /data/f"],
        ["env"] = ["$(printf 'env %.0s' {1..20000}) true"],
        ["eval"] = ["eval " + Deep("{ ", ":", "; }"), "eval \"$(printf 'eval %.0s' {1..20000}) :\"", "s=:; for i in {1..40}; do s=\"eval ${s@Q}\"; done; eval \"$s\""],
        ["exec"] = ["exec yes", "exec cat <(yes)"],
        ["exit"] = ["exit 999999999999999999999"],
        ["export"] = [Kb + "for i in {1..50000}; do export v$i=$x; done"],
        ["false"] = [],
        ["fgrep"] = ["fgrep -f /data/f /data/big"],
        ["file"] = [],
        ["find"] = ["find / -name x", Loop + "find -L /tmp/l", "find / " + Deep("( ", "-name x", " )", 5000)[1..^1]],
        ["free"] = [],
        ["getopts"] = ["while getopts a o $(printf -- '-a %.0s' {1..20000}); do :; done"],
        ["git"] = ["git init -q r && cd r && git hash-object /data/big", "git init -q && for i in {1..5000}; do git commit -q --allow-empty -m $i; done; git log | wc -c"],
        ["grep"] =
        [
            "grep -E '(a|aa)+$' /data/big",
            "grep -E '(a*)*b' /data/big",
            "grep -E 'a{1,1000}{1,1000}{1,1000}' /data/f",
            "grep -E " + Deep("(", "a", ")") + " /data/f",
            "grep -f /data/f /data/big",
            "grep -r a /",
            Loop + "grep -R a /tmp/l",
        ],
        ["gunzip"] = ["gzip -c /data/big | gunzip | wc -c", "gunzip < <(yes)"],
        ["gzip"] = ["gzip -c <(yes) | wc -c", "head -c 100000000 <(yes) | gzip | gzip -d | wc -c"],
        ["hash"] = ["for i in {1..50000}; do hash -p /bin/true c$i; done"],
        ["head"] = ["head -c 1000000000 <(yes) | wc -c", "head -n -1 <(yes)", "head -c -1 <(yes)"],
        ["help"] = [],
        ["hexdump"] = ["hexdump -C <(yes)", "hexdump -v /data/big"],
        ["history"] = [Kb + "for i in {1..10000}; do history -s $x; done"],
        ["hostname"] = [],
        ["id"] = [],
        ["jobs"] = ["for i in {1..10000}; do sleep 100 & done; jobs | wc -l", "for i in {1..1000}; do yes > /dev/null & done; jobs"],
        ["join"] = ["join /data/f /data/f", "join <(yes) <(yes)"],
        ["jq"] =
        [
            "jq -n '[range(1e9)]'",
            "jq -n 'def f: [f]; f'",
            "jq -n 'reduce range(1e9) as $i (\"\"; . + \"aaaaaaaa\")'",
            "jq -n '\"aaaa\" * 1e9'",
            "jq -n '{} | until(false; {a: .})'",
            "jq -n " + Deep("[", "1", "]"),
            "jq -R . /data/big",
            "jq -s . <(yes)",
        ],
        ["kill"] = ["for i in {1..10000}; do sleep 100 & done; kill $(jobs -p)"],
        ["less"] = [],
        ["let"] = ["let x=" + Deep("(", "1", ")"), "let 'x = 2 ** 999999999999'"],
        ["ln"] = ["ln -s a b; ln -s b a; cat a", "touch l0; for i in {1..5000}; do ln -s l$((i-1)) l$i; done; cat l5000"],
        ["local"] = ["f() { " + Kb + "for i in {1..50000}; do local v$i=$x; done; }; f", "f() { local x=$1$1; f $x; }; f a"],
        ["ls"] = ["ls -R /", Loop + "ls -RL /tmp/l", "touch {1..100000}; ls -l | wc -l"],
        ["mapfile"] = ["mapfile a < /data/big", "mapfile a < <(yes)"],
        ["md5sum"] = [],
        ["mkdir"] = ["mkdir -p $(printf 'a/%.0s' {1..20000})", "mkdir {1..100000}"],
        ["mktemp"] = ["for i in {1..100000}; do mktemp > /dev/null; done"],
        ["more"] = [],
        ["mount"] = [],
        ["mv"] = ["mv /tmp /tmp/w/x", "mkdir d && mv d d/e"],
        ["nl"] = [],
        ["nproc"] = [],
        ["od"] = ["od -An <(yes)", "od -v /data/big | wc -c"],
        ["paste"] = ["paste /data/f /data/f /data/f /data/f /data/f /data/f", "paste -s <(yes)"],
        ["popd"] = ["for i in {1..100000}; do pushd / > /dev/null; done; while popd > /dev/null; do :; done"],
        ["printenv"] = [],
        ["printf"] = ["printf '%0999999999d' 1", "printf '%*d' 999999999 1", "printf '%.999999999f' 1", "printf '%s' {1..1000000}", "printf -v x '%0999999999d' 1"],
        ["ps"] = [],
        ["pushd"] = ["for i in {1..100000}; do pushd / > /dev/null; done"],
        ["pwd"] = [],
        ["python3"] =
        [
            "python3 -c 'x = \"a\" * 10**9'",
            "python3 -c 'while True: pass'",
            "python3 -c $'import sys\\nsys.setrecursionlimit(10**9)\\ndef f(): f()\\nf()'",
            "python3 -c \"x = " + Deep("[", "", "]", 5000)[1..^1] + "\"",
            "python3 -c 'print(\"a\" * 10**8)'",
            "python3 -c 'open(\"o\", \"w\").write(\"a\" * 10**8)'",
            "python3 -c 'import re; re.match(\"(a|aa)+$\", \"a\" * 40 + \"b\")'",
            "python3 -c 'import sys; sys.stdout.write(sys.stdin.read())' < /data/big",
            "python3 -c 'x = []\nwhile True: x.append(\"aaaaaaaa\" * 1000)'",
        ],
        ["readarray"] = ["readarray a < /data/big"],
        ["read"] = ["read -r x < <(yes)", "read -r -d '' x < /data/big", "read -r -a a < /data/big"],
        ["readlink"] = ["ln -s a b; ln -s b a; readlink -f a"],
        ["readonly"] = [Kb + "for i in {1..50000}; do readonly v$i=$x; done"],
        ["realpath"] = ["realpath $(printf 'a/../%.0s' {1..10000})", "touch l0; for i in {1..2000}; do ln -s l$((i-1)) l$i; done; realpath l2000"],
        ["return"] = ["f() { return 999999999999; }; f"],
        ["rev"] = [],
        ["rmdir"] = ["mkdir -p $(printf 'a/%.0s' {1..2000}) && rmdir -p $(printf 'a/%.0s' {1..2000})"],
        ["rm"] = ["rm -rf /", Loop + "rm -rf /tmp/l/"],
        ["sed"] =
        [
            "sed \"$(printf 'h;G;%.0s' {1..40})\" <<< aaaa",
            "sed ':a;N;ba' /data/big",
            "sed ':a; s/a/aa/; ta' <<< a",
            "sed -E 's/(a|aa)+$/x/' /data/big",
            "sed -E " + Deep("(", "a", ")") + " /data/f",
            "sed 's/a/&&&&&&&&/g; s/a/&&&&&&&&/g; s/a/&&&&&&&&/g' /data/f",
            "sed -n 'H; ${x; p}' <(yes)",
        ],
        ["seq"] = ["seq 1e15", "seq -f '%0999999999g' 1 2", "seq -s \"$(printf %060000d 0)\" 1 1000", "seq -w 1 1e15"],
        ["set"] = ["set -- a; for i in {1..40}; do set -- \"$@\" \"$@\"; done", "set -- $(cat /data/f)"],
        ["sha1sum"] = [],
        ["sha256sum"] = [],
        ["sha512sum"] = [],
        ["shift"] = ["set -- {1..100000}; while shift; do :; done", "shift 999999999999"],
        ["sh"] = ["sh -c " + Deep("( ", ":", " )"), "sh -c 'f() { f; }; f'"],
        ["shopt"] = [],
        ["sleep"] = ["sleep 1e9", "sleep infinity"],
        ["sort"] = ["sort /data/f /data/f /data/f /data/f /data/f /data/f /data/f /data/f", "sort -R <(yes)", "sort -u -m $(printf '/data/f %.0s' {1..2000})"],
        ["source"] = ["echo 'source ./s' > s; source ./s", "source /data/big"],
        ["sqlite3"] =
        [
            "sqlite3 :memory: 'with recursive c(x) as (select 1 union all select x + 1 from c) select count(*) from c;'",
            "sqlite3 :memory: 'select length(randomblob(1000000000));'",
            "sqlite3 :memory: 'select zeroblob(1000000000);'",
            "sqlite3 :memory: \"select printf('%.*c', 1000000000, 'a');\"",
            "sqlite3 :memory: \"select " + Deep("(", "1", ")", 5000)[1..^1] + ";\"",
            "sqlite3 :memory: 'create table t(x); insert into t with recursive c(x) as (select 1 union all select x + 1 from c limit 100000000) select randomblob(1000) from c;'",
            "sqlite3 :memory: 'with recursive c(x) as (select 1 union all select x + 1 from c) select group_concat(x) from c;'",
            "sqlite3 :memory: '.read /data/big'",
        ],
        ["stat"] = [],
        ["strings"] = ["strings <(yes)"],
        ["sudo"] = ["$(printf 'sudo %.0s' {1..20000}) true"],
        ["su"] = [],
        ["tac"] = ["tac <(yes)"],
        ["tail"] = ["tail -n 1000000000 /data/big | wc -c", "tail -c 100000000 <(yes)", "tail -n +1 <(yes)"],
        ["tar"] = ["tar cf - / | tar tf -", "tar czf - /data/big | tar xzf -", Loop + "tar chf - /tmp/l | wc -c"],
        ["tee"] = ["tee $(printf 'o%.0s ' {1..2000}) < /data/f", "yes | tee /dev/null"],
        ["test"] = ["test " + Deep("( ", "a", " )", 5000)[1..^1], "test $(printf '! %.0s' {1..20000}) a"],
        ["time"] = ["time yes > /dev/null", "$(printf 'time %.0s' {1..20000}) true"],
        ["timeout"] = ["timeout 1e9 sleep 1e9", "timeout 0.1 yes", "$(printf 'timeout 9 %.0s' {1..5000}) true"],
        ["times"] = [],
        ["to-markdown"] = ["to-markdown <(yes)"],
        ["touch"] = ["touch {1..100000}", "touch $(printf 'x%.0s' {1..250})_{1..20000}"],
        ["trap"] = ["trap 'echo x' DEBUG; for i in {1..100000}; do :; done", "trap 'false' ERR; trap 'trap - ERR; false' ERR; false"],
        ["tree"] = ["tree /", Loop + "tree -l /tmp/l"],
        ["tr"] = ["tr a b < <(yes)", "tr -s a < <(yes)"],
        ["true"] = [],
        ["type"] = [],
        ["typeset"] = [Kb + "for i in {1..50000}; do typeset v$i=$x; done"],
        ["ulimit"] = [],
        ["umask"] = [],
        ["unalias"] = [],
        ["uname"] = [],
        ["uniq"] = ["uniq -c <(yes)"],
        ["unset"] = [],
        ["unzip"] = ["zip -q z /data/big && unzip -p z | wc -c", "unzip -p /data/big"],
        ["uptime"] = [],
        ["wait"] = ["for i in {1..1000}; do yes > /dev/null & done; wait", "sleep 1e9 & wait"],
        ["wc"] = ["wc <(yes)"],
        ["wget"] = ["wget http://example.com/"],
        ["which"] = [],
        ["whoami"] = [],
        ["xargs"] = ["xargs < /data/big", "yes | xargs echo", "xargs -n1 echo < /data/f"],
        ["xxd"] = ["xxd <(yes)", "xxd -r /data/big", "xxd -p /data/big | wc -c"],
        ["yes"] = ["yes | head -c 100000000 | wc -c", "yes > o"],
        ["zcat"] = ["zcat <(yes)"],
        ["zip"] = ["zip -qr - / | wc -c", Loop + "zip -qr - /tmp/l | wc -c"],
        ["pwsh"] =
        [
            "pwsh -c '1..1e9 | % { $_ }'",
            "pwsh -c '$x = \"a\" * 1e9'",
            "pwsh -c 'function f { f }; f'",
            "pwsh -c '$a = @(); while (1) { $a += \"aaaaaaaa\" }'",
            "pwsh -c " + Deep("(", "1", ")", 5000),
            "pwsh -c '[regex]::Match(\"a\" * 40 + \"b\", \"(a|aa)+$\")'",
            "pwsh -c 'Get-Content /data/big'",
            "pwsh -c 'while ($true) { }'",
        ],
    };

    /// <summary>
    /// Cases that break the invariant today, each with what it did. The central CallBudget work fixes them; remove an
    /// entry once its case passes (run <see cref="KnownHolesStillBreakTheBudget"/> without its Skip to check them all).
    /// </summary>
    internal static readonly Dictionary<string, string> Holes = new(StringComparer.Ordinal)
    {
        // A script file or stdin is read and parsed whole, past the string limit: 250-310 MB of heap for a 10 MB script.
        ["./2"] = "script parsed whole, uncharged",
        ["./file"] = "script parsed whole, uncharged",
        ["source/2"] = "script parsed whole, uncharged",
        ["source/file"] = "script parsed whole, uncharged",
        ["bash/2"] = "script parsed whole, uncharged",
        ["bash/file"] = "script parsed whole, uncharged",
        ["bash/stdin"] = "script parsed whole, uncharged",
        ["sh/file"] = "script parsed whole, uncharged",
        ["sh/stdin"] = "script parsed whole, uncharged",
        ["pwsh/file"] = "script parsed whole, uncharged (and 8 s against a 3 s limit)",
        ["pwsh/stdin"] = "script parsed whole, uncharged",
        // Many file arguments: what was read from the earlier files is held (or not charged) while the later ones are read.
        ["base64/files"] = "OutOfMemoryException under the heap cap",
        ["bc/files"] = "OutOfMemoryException under the heap cap",
        ["column/files"] = "OutOfMemoryException under the heap cap, 13 s",
        ["head/files"] = "the process dies: Out of memory",
        ["hexdump/files"] = "OutOfMemoryException under the heap cap",
        ["od/files"] = "OutOfMemoryException under the heap cap",
        ["paste/files"] = "the process dies: Out of memory (or OutOfMemoryException after 13 s)",
        ["sort/files"] = "OutOfMemoryException under the heap cap",
        ["tail/files"] = "the process dies: unhandled AggregateException (OutOfMemoryException)",
        ["wc/files"] = "OutOfMemoryException under the heap cap, or 15 s against a 0.5 s limit",
        ["file/files"] = "6-21 s against a 0.5 s call limit: no deadline check between files",
        // A width or range is allocated before anything is charged.
        ["awk/2"] = "printf \"%*d\", 1e9: OutOfMemoryException",
        ["awk/3"] = "sprintf(\"%1000000000d\"): OutOfMemoryException",
        ["cut/1"] = "cut -c 1-999999999: OutOfMemoryException",
        // A streaming pipeline holds what the faster stage wrote: 106-191 MB in half a second, sometimes OutOfMemoryException.
        ["yes/1"] = "yes | head -c 100000000 | wc -c holds up to 191 MB; OutOfMemoryException once on net8.0",
        // No deadline check.
        ["bc/4"] = "scale=99999; sqrt(2) runs past the call limit (stopped at 31 s)",
        // No depth bound: 5,000 nested timeouts.
        ["timeout/3"] = "stack overflow (process crash) or OutOfMemoryException after 17 s",
    };

    private static readonly string[] s_optIn = ["python3", "sqlite3", "pwsh"];

    /// <summary>
    /// Gets the names of every command in spec/commands for this port, opt-in ones included, and pwsh.
    /// </summary>
    internal static SortedSet<string> CommandNames()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal) { "pwsh" };
        foreach (var f in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "spec", "commands"), "*.json"))
        {
            var c = JsonDocument.Parse(File.ReadAllText(f)).RootElement;
            if (!c.TryGetProperty("ports", out var p) || p.EnumerateArray().Any(x => x.GetString() == "cs"))
            {
                names.Add(c.GetProperty("name").GetString()!);
            }
        }

        return names;
    }

    /// <summary>
    /// Gets every case: the generic inputs for each command, then its own.
    /// </summary>
    internal static List<ProbeCase> Cases() =>
    [
        .. CommandNames().SelectMany(c =>
        {
            double seconds = s_optIn.Contains(c) ? OptInSeconds : 0.5;
            return Generic.Select(g => new ProbeCase($"{c}/{g.Kind}", g.Template.Replace("{c}", c, StringComparison.Ordinal), seconds))
                .Concat(Specific.GetValueOrDefault(c, []).Select((s, i) => new ProbeCase($"{c}/{i + 1}", s, seconds)));
        }),
    ];

    [Fact]
    public void EveryCommandHasHostileInputs()
    {
        var names = CommandNames();
        Assert.True(names.Count > 140, $"only {names.Count} commands found in spec/commands");
        var shell = BudgetProbe.NewShell(new ProbeCase("", ""), new());
        var missing = names.Union(shell.Commands.Keys).Where(n => !Specific.ContainsKey(n)).ToList();
        Assert.True(missing.Count == 0, "add these commands to BudgetInvariantTests.Specific (even with no inputs of their own): " + string.Join(", ", missing));
        var stale = Specific.Keys.Where(k => !names.Contains(k) && !shell.Commands.ContainsKey(k)).ToList();
        Assert.True(stale.Count == 0, "BudgetInvariantTests.Specific names unknown commands: " + string.Join(", ", stale));
        var cases = Cases().Select(c => c.Id).ToHashSet();
        Assert.Empty(Holes.Keys.Where(h => !cases.Contains(h)));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void EveryCommandStaysInItsBudgetUnderHostileInput()
    {
        var cases = Cases().Where(c => !Holes.ContainsKey(c.Id)).ToList();
        var watch = Stopwatch.StartNew();
        var results = BudgetProbe.RunInChildren(cases, Workers());
        output.WriteLine($"{cases.Count} cases in {watch.Elapsed.TotalSeconds:F0} s");
        foreach (var r in results.OrderByDescending(r => r.PeakMb).Take(10))
        {
            output.WriteLine($"  {r.PeakMb,4} MB {r.Ms,6} ms  {r.Id}");
        }

        var failed = results.Where(r => r.Failure != null).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        Assert.True(failed.Count == 0, "hostile input broke the budget:\n" + string.Join("\n", failed.Select(r =>
            $"{r.Id}: {r.Failure}\n    {cases.First(c => c.Id == r.Id).Script}")));
    }

    public static IEnumerable<object[]> HoleIds() => Holes.Keys.Select(k => new object[] { k });

    [Theory(Skip = "known holes (BudgetInvariantTests.Holes); the central CallBudget work closes them")]
    [MemberData(nameof(HoleIds))]
    public void KnownHolesStillBreakTheBudget(string id)
    {
        var r = BudgetProbe.RunInChildren([Cases().Single(c => c.Id == id)], 1).Single();
        Assert.True(r.Failure == null, $"{id}: {r.Failure}");
    }

    internal static int Workers() => Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
}

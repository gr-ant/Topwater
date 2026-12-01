// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Tests;

public class ShellTests
{
    private static async Task<ShellResult> RunAsync(Shell shell, string cmd) => await shell.RunAsync(cmd);

    private static async Task<string> OutAsync(Shell shell, string cmd)
    {
        var r = await shell.RunAsync(cmd);
        Assert.True(r.ExitCode == 0, $"`{cmd}` exited {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public async Task FilesystemPersistsAcrossCallsAsync()
    {
        var sh = new Shell();
        await OutAsync(sh, "mkdir -p proj/src && cd proj");
        await OutAsync(sh, "echo 'line one' > src/a.txt && echo 'line two' >> src/a.txt");
        Assert.Equal("/home/agent/proj\n", await OutAsync(sh, "pwd"));
        Assert.Equal("line one\nline two\n", await OutAsync(sh, "cat src/a.txt"));
        await OutAsync(sh, "cp src/a.txt src/b.txt && mv src/b.txt c.txt && touch src/z.md");
        Assert.Equal("c.txt\nsrc\n", await OutAsync(sh, "ls"));
        Assert.Equal("src/a.txt\nsrc/z.md\n", await OutAsync(sh, "ls src/*"));
        Assert.Equal("./src/a.txt\n", await OutAsync(sh, "find . -name '*.txt' -path '*src*'"));
        Assert.Equal(".\n├── c.txt\n└── src\n    ├── a.txt\n    └── z.md\n\n1 directory, 3 files\n", await OutAsync(sh, "tree"));
        await OutAsync(sh, "rm -r src");
        Assert.False(sh.Fs.Exists("/home/agent/proj/src"));
    }

    [Fact]
    public async Task HeredocsAndRedirectsAsync()
    {
        var sh = new Shell();
        await OutAsync(sh, "NAME=world\ncat > hi.txt <<EOF\nhello $NAME\nEOF\ncat > raw.txt <<'EOF'\nhello $NAME\nEOF");
        Assert.Equal("hello world\n", sh.Fs.ReadAllText("/home/agent/hi.txt"));
        Assert.Equal("hello $NAME\n", sh.Fs.ReadAllText("/home/agent/raw.txt"));

        var r = await RunAsync(sh, "cat nope 2>&1 > out.txt; cat missing > all.txt 2>&1");
        Assert.Contains("No such file", r.Stdout);
        Assert.Contains("No such file", sh.Fs.ReadAllText("/home/agent/all.txt"));
        Assert.Equal("", await OutAsync(sh, "cat missing 2>/dev/null; true"));
        Assert.Equal("1\n3\n", await OutAsync(sh, "wc -l < hi.txt; wc -l <<< 'x' > /dev/null; printf 'a\\nb\\nc\\n' | wc -l"));
    }

    [Fact]
    public async Task TextToolsAsync()
    {
        var sh = new Shell();
        sh.Fs.WriteAllText("/home/agent/log.txt", "info start\nERROR disk full\ninfo retry\nerror again\ninfo done\n");
        Assert.Equal("2:ERROR disk full\n4:error again\n", await OutAsync(sh, "grep -in error log.txt"));
        Assert.Equal("2\n", await OutAsync(sh, "grep -ci 'error' log.txt"));
        Assert.Equal("info start\n--\ninfo retry\nerror again\n", await OutAsync(sh, "grep -B1 -i 'start\\|again' log.txt | grep -v ERROR"));
        Assert.Equal("ERROR disk full\n", await OutAsync(sh, "grep -E 'disk|nothing' log.txt"));
        Assert.Equal("./log.txt:3\n", await OutAsync(sh, "grep -rc info . | grep -v '/\\.'"));
        Assert.Equal("info done\n", await OutAsync(sh, "tail -1 log.txt"));
        Assert.Equal("info start\nERROR disk full\n", await OutAsync(sh, "head -n 2 log.txt"));
        Assert.Equal("ERROR disk full\ninfo retry\n", await OutAsync(sh, "sed -n '2,3p' log.txt"));
        Assert.Equal("INFO start\n", await OutAsync(sh, "sed 's/info/INFO/g' log.txt | head -1"));
        Assert.Equal("[info] start\n", await OutAsync(sh, "sed -E 's/^(\\w+) /[\\1] /' log.txt | head -1"));
        await OutAsync(sh, "sed -i '/^info/d' log.txt");
        Assert.Equal("ERROR disk full\nerror again\n", await OutAsync(sh, "cat log.txt"));
        Assert.Equal("      2 b\n      1 a\n", await OutAsync(sh, "printf 'b\\na\\nb\\n' | sort | uniq -c | sort -rn"));
        Assert.Equal("b,c\n", await OutAsync(sh, "echo a,b,c | cut -d, -f2-"));
        Assert.Equal("HELLO\n", await OutAsync(sh, "echo hello | tr a-z A-Z"));
        Assert.Equal("hi\n", await OutAsync(sh, "echo hi | tee copy.txt && cat copy.txt >/dev/null"));
        Assert.Equal("ERROR disk full\n", await OutAsync(sh, "ls *.txt | grep log | xargs grep -h disk"));
    }

    [Fact]
    public async Task JqSubsetAsync()
    {
        var sh = new Shell();
        sh.Fs.WriteAllText("/home/agent/o.json", """{"orders":[{"id":1,"status":"open","total":5},{"id":2,"status":"shipped","total":7.5}]}""");
        Assert.Equal("2\n", await OutAsync(sh, "jq '.orders | length' o.json"));
        Assert.Equal("open\nshipped\n", await OutAsync(sh, "jq -r '.orders[].status' o.json"));
        Assert.Equal("2\n", await OutAsync(sh, "jq '.orders[] | select(.status == \"shipped\") | .id' o.json"));
        Assert.Equal("[1,2]\n", await OutAsync(sh, "cat o.json | jq -c '[.orders[].id]'"));
        Assert.Equal("12.5\n", await OutAsync(sh, "jq 'map(.total) | add' <<< \"$(jq -c .orders o.json)\""));
        Assert.Equal("[\"orders\"]\n", await OutAsync(sh, "jq -c keys o.json"));
    }

    [Fact]
    public async Task ErrorsAreBashLikeAsync()
    {
        var sh = new Shell();
        var r = await RunAsync(sh, "frobnicate --now");
        Assert.Equal(127, r.ExitCode);
        Assert.Contains("frobnicate: command not found", r.Stderr);

        r = await RunAsync(sh, "echo 'unterminated");
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("unexpected EOF", r.Stderr);

        r = await RunAsync(sh, "coproc cat");
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("not supported", r.Stderr);

        r = await RunAsync(sh, "cat nope.txt");
        Assert.Equal(1, r.ExitCode);
        Assert.Equal("cat: nope.txt: No such file or directory\n", r.Stderr);
        Assert.Equal("cat: nope.txt: No such file or directory\n[exit code 1]", r.ToToolOutput());

        r = await RunAsync(sh, "ls -y");
        Assert.Equal("ls: invalid option -- 'y'\nTry 'ls --help' for more information.\n", r.Stderr);
    }

    [Fact]
    public async Task FakeSystemAsync()
    {
        var sh = new Shell(new ShellOptions { User = "dev", Hostname = "box" });
        Assert.Equal("dev\nbox\nLinux\n/home/dev\n", await OutAsync(sh, "whoami; hostname; uname; echo $HOME"));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}\n$", await OutAsync(sh, "date +%F"));
        Assert.Equal("/usr/bin/grep\n", await OutAsync(sh, "which grep"));
        Assert.Contains("1  whoami; hostname", await OutAsync(sh, "history"));
        await OutAsync(sh, "alias ll='ls -la'");
        Assert.Contains("..", await OutAsync(sh, "ll"));
    }

    // ---------- custom tools ----------

    public enum Units { Metric, Imperial }

    public class WeatherTools
    {
        [Command("weather", Description = "Get the forecast for a city")]
        public string Forecast([Description("City name")] string city, int days = 1, Units units = Units.Metric, bool verbose = false) =>
            $"{city}: {days} day(s), {units}{(verbose ? " (verbose)" : "")}";

        [Command("orders")]
        public async Task<object> OrdersAsync(string[] ids)
        {
            await Task.Yield();
            return ids.Select(id => new { id, status = "open" });
        }

        [Command("count-lines")]
        public static int CountLines(CommandContext ctx)
        {
            ctx.Stdout.WriteLine(Builtins_SplitCount(ctx.StdinText));
            return 0;
        }

        private static int Builtins_SplitCount(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    [Fact]
    public async Task AttributeCommandsAsync()
    {
        var sh = new Shell().Register(new WeatherTools());
        Assert.Equal("Paris: 1 day(s), Metric\n", await OutAsync(sh, "weather Paris"));
        Assert.Equal("Oslo: 3 day(s), Imperial (verbose)\n", await OutAsync(sh, "weather --city Oslo --days=3 --units imperial --verbose"));
        Assert.Contains("\"status\": \"open\"", await OutAsync(sh, "orders 1 2"));
        Assert.Equal("2\n", await OutAsync(sh, "printf 'a\\nb\\n' | count-lines"));
        Assert.Equal("Paris: 1 day(s), Metric\n", await OutAsync(sh, "weather Paris > w.txt && cat w.txt"));

        var help = await OutAsync(sh, "weather --help");
        Assert.Contains("Usage: weather --city <text> [--days <int>]", help);
        Assert.Contains("City name (required)", help);
        Assert.Contains("(metric|imperial)", help);

        var r = await RunAsync(sh, "weather");
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("missing required option --city", r.Stderr);
        r = await RunAsync(sh, "weather Rome --days soon");
        Assert.Contains("invalid value 'soon' for --days: expected int", r.Stderr);
        Assert.Contains("weather", await OutAsync(sh, "help"));
    }

    [Fact]
    public async Task FluentCommandsAsync()
    {
        var sh = new Shell();
        sh.Register("deploy", async ctx =>
        {
            await ctx.Stdout.WriteLineAsync($"deploying {string.Join(",", ctx.Args)}");
            return ctx.Args.Count == 0 ? 1 : 0;
        }, "Deploy a service");
        Assert.Equal("deploying api\n", await OutAsync(sh, "deploy api"));
        Assert.Equal(1, (await RunAsync(sh, "deploy")).ExitCode);
        Assert.Equal("/usr/bin/deploy\n", await OutAsync(sh, "which deploy"));
    }

    [Fact]
    public async Task ToolOutputAsync()
    {
        var sh = new Shell();
        Assert.Equal("(no output)", await BashTool.ExecuteAsync(sh, "true"));
        var big = (await sh.RunAsync("seq_missing")).ToToolOutput();
        Assert.EndsWith("[exit code 127]", big);
        sh.Fs.WriteAllText("/big.txt", new string('x', 40_000));
        Assert.Contains("output truncated", await BashTool.ExecuteAsync(sh, "cat /big.txt"));
    }

    [Fact]
    public async Task EachCallCountsLinesFromOneAsync()
    {
        var sh = new Shell();
        await sh.RunAsync("true\ntrue\ntrue\ntrue\ntrue");
        var r = await sh.RunAsync("while read l; do :; done < /nofile");
        Assert.Equal("bash: line 1: /nofile: No such file or directory\n", r.Stderr);
        r = await sh.RunAsync("true\ntrue\nif true; then :; fi > /nope/z");
        Assert.Equal("bash: line 3: /nope/z: No such file or directory\n", r.Stderr);
    }

    [Fact]
    public async Task ACallCanBeGivenItsStandardInputAsync()
    {
        var sh = new Shell(new ShellOptions { MaxStringBytes = 1000 });
        var none = CancellationToken.None;
        Assert.Equal("2\n", (await sh.RunAsync("wc -l", "a\nb\n"u8.ToArray(), none)).Stdout);
        Assert.Equal("a b\n", (await sh.RunAsync("read x; read y; echo $x $y", "a\nb\n"u8.ToArray(), none)).Stdout);
        // Bytes, not text: every byte value arrives as it is.
        var all = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        Assert.Equal("256 e2c865db4162bed963bfaa9ef6ac18f0\n", (await sh.RunAsync("cat > f; echo $(wc -c < f) $(md5sum < f | cut -c1-32)", all, none)).Stdout);
        Assert.Equal("", (await sh.RunAsync("cat", default)).Stdout); // The overload without input is still the one default picks.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sh.RunAsync("cat", new byte[1001], none));
        sh.StartRecording();
        await Assert.ThrowsAsync<InvalidOperationException>(() => sh.RunAsync("cat", "x"u8.ToArray(), none));
    }
}

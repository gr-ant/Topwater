// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Tests the audit trail (decision 056, TW007): one chained record per call, what it holds, and that the verifier catches
/// every change to a log.
/// </summary>
public class AuditTests
{
    private static readonly byte[] s_key = Encoding.ASCII.GetBytes("0123456789abcdef-test-key");

    private sealed class Net : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok\n") });
        }
    }

    private static (Shell Shell, List<string> Log) Make(Func<AuditOptions, AuditOptions>? audit = null, Func<ShellOptions, ShellOptions>? options = null, List<string>? log = null)
    {
        log ??= [];
        var sink = log;
        var a = new AuditOptions { Sink = sink.Add, Key = s_key };
        var o = new ShellOptions { Audit = audit?.Invoke(a) ?? a };
        return (new Shell(options?.Invoke(o) ?? o), log);
    }

    private static JsonObject Record(string line) => JsonNode.Parse(line)!.AsObject();

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    [Fact]
    public async Task OffWritesNothingAsync()
    {
        var sh = new Shell();
        Assert.Null(sh.AuditChain);
        Assert.Null(sh.AuditHead);
        Assert.Equal("hi\n", (await sh.RunAsync("echo hi")).Stdout);
    }

    [Fact]
    public async Task OneChainedRecordPerCallAsync()
    {
        var (sh, log) = Make(a => new AuditOptions { Sink = a.Sink, Key = a.Key, Principal = "entra:t:o" });
        Assert.Equal(new string('0', 64), sh.AuditHead);
        var r1 = await sh.RunAsync("echo secret-value");
        await sh.RunAsync("false");
        Assert.Equal(2, log.Count);

        var first = Record(log[0]);
        Assert.Equal(1, (int)first["v"]!);
        Assert.Equal(sh.AuditChain, (string)first["chain"]!);
        Assert.Equal(1, (long)first["seq"]!);
        Assert.Equal("entra:t:o", (string)first["principal"]!);
        Assert.Equal(Sha("echo secret-value"), (string)first["command_sha256"]!);
        Assert.Equal(0, (int)first["exit"]!);
        Assert.Equal(Sha(r1.Stdout), (string)first["stdout_sha256"]!);
        Assert.Equal(Sha(r1.ToToolOutput()), (string)first["tool_output_sha256"]!);
        Assert.Equal(new string('0', 64), (string)first["prev"]!);
        Assert.DoesNotContain("secret-value", log[0]); // Command text only with IncludeSensitiveData.

        var second = Record(log[1]);
        Assert.Equal(2, (long)second["seq"]!);
        Assert.Equal(1, (int)second["exit"]!);
        Assert.Equal((string)first["mac"]!, (string)second["prev"]!);
        Assert.Equal((string)second["mac"]!, sh.AuditHead);

        var ok = AuditLog.Verify(log, s_key);
        Assert.True(ok.IsValid, ok.Problem);
        Assert.Equal(2, ok.Records);
        Assert.Equal(sh.AuditHead, ok.Heads[sh.AuditChain!]);
    }

    [Fact]
    public async Task VerifierCatchesEveryChangeAsync()
    {
        var (sh, log) = Make();
        for (int i = 0; i < 4; i++)
        {
            await sh.RunAsync($"echo {i}");
        }

        Assert.True(AuditLog.Verify(log, s_key).IsValid);
        Assert.False(AuditLog.Verify(log, Encoding.ASCII.GetBytes("another-key-of-16+bytes")).IsValid);
        Assert.False(AuditLog.Verify(log).IsValid); // Keyed records are not plain SHA-256.

        void Bad(List<string> changed, int line)
        {
            var v = AuditLog.Verify(changed, s_key);
            Assert.False(v.IsValid);
            Assert.Equal(line, v.FirstBadLine);
        }

        Bad([log[0], log[1].Replace("\"exit\":0", "\"exit\":1", StringComparison.Ordinal), log[2], log[3]], 2); // edited
        Bad([log[0], log[2], log[3]], 2); // removed
        Bad([log[0], log[2], log[1], log[3]], 2); // reordered
        Bad([log[0], log[1], log[1], log[2]], 3); // duplicated
        Bad([log[1], log[2], log[3]], 1); // head cut off
        Bad([log[0], log[1], "{\"v\":1}", log[2]], 3); // forged junk

        // Cutting the tail still verifies, but ends at an older head than the shell's.
        var cut = AuditLog.Verify(log.Take(3), s_key);
        Assert.True(cut.IsValid);
        Assert.NotEqual(sh.AuditHead, cut.Heads[sh.AuditChain!]);

        // A record of another shell with the same key can't be spliced in.
        var (other, otherLog) = Make();
        await other.RunAsync("echo 1");
        await other.RunAsync("echo 2");
        Bad([log[0], otherLog[1], log[2]], 2);
    }

    [Fact]
    public async Task InterleavedChainsAndUnkeyedLogsVerifyAsync()
    {
        var shared = new List<string>();
        var (a, _) = Make(o => new AuditOptions { Sink = o.Sink }, log: shared);
        var (b, _) = Make(o => new AuditOptions { Sink = o.Sink }, log: shared);
        await a.RunAsync("echo a1");
        await b.RunAsync("echo b1");
        await a.RunAsync("echo a2");
        await b.RunAsync("echo b2");
        var v = AuditLog.Verify(shared);
        Assert.True(v.IsValid, v.Problem);
        Assert.Equal(4, v.Records);
        Assert.Equal(2, v.Heads.Count);
        Assert.NotEqual(a.AuditChain, b.AuditChain);
    }

    [Fact]
    public async Task RecordsEffectsAndRequestsWithoutQueriesAsync()
    {
        var net = new Net();
        int asked = 0;
        var (sh, log) = Make(options: o => new ShellOptions
        {
            Audit = o.Audit,
            EffectApprover = (r, _) => ValueTask.FromResult(new EffectDecision(asked++ == 0, "change freeze")),
        });
        sh.AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, ApprovalMethods = ["POST"], Handler = net, Credentials = new(StringComparer.OrdinalIgnoreCase) { ["api.test"] = () => "Bearer hunter2-0123456789" } });
        await sh.RunAsync("curl -s 'http://api.test/a?token=abc'; curl -s -d hello 'http://u:pw@api.test/b?x=1#frag'; curl -s -d again http://api.test/c; curl -s -d again http://api.test/c");
        var rec = Record(Assert.Single(log));
        Assert.DoesNotContain("token=abc", log[0]);
        Assert.DoesNotContain("hunter2", log[0]);
        Assert.DoesNotContain("pw@", log[0]);
        Assert.DoesNotContain("frag", log[0]);

        var web = rec["web"]!.AsArray();
        Assert.Equal("http://api.test/a", (string)web[0]!["url"]!);
        Assert.Equal(200, (int)web[0]!["status"]!);
        Assert.Contains(web, w => (string?)w!["error"] == "refused");

        var effects = rec["effects"]!.AsArray();
        Assert.Equal(3, effects.Count);
        Assert.True((bool)effects[0]!["approved"]!);
        Assert.Equal("http://api.test/b", (string)effects[0]!["target"]!);
        Assert.Equal(Sha("hello"), (string)effects[0]!["body_sha256"]!);
        Assert.False((bool)effects[1]!["approved"]!);
        Assert.Equal("change freeze", (string)effects[1]!["reason"]!);
        Assert.Equal("web", (string)effects[1]!["kind"]!);
        Assert.True((bool)effects[2]!["repeat"]!); // Refused again without asking, but still on the record.
        Assert.True(AuditLog.Verify(log, s_key).IsValid);
    }

    [Fact]
    public async Task SensitiveDataOnlyWhenAskedAsync()
    {
        var net = new Net();
        var (sh, log) = Make(a => new AuditOptions { Sink = a.Sink, Key = a.Key, IncludeSensitiveData = true });
        sh.AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Handler = net });
        await sh.RunAsync("curl -s 'http://api.test/a?q=1'");
        var rec = Record(log[0]);
        Assert.Equal("curl -s 'http://api.test/a?q=1'", (string)rec["command"]!);
        Assert.Equal("http://api.test/a?q=1", (string)rec["web"]![0]!["url"]!);
    }

    [Fact]
    public async Task RecordsLabelViolationsAsync()
    {
        var net = new Net();
        var (sh, log) = Make(options: o => new ShellOptions { Audit = o.Audit, Labels = new LabelOptions { Mode = LabelMode.Enforce } });
        sh.AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Methods = ["GET", "POST"], Handler = net });
        sh.Fs.WriteAllText("/tmp/priv", "salary 1\n");
        sh.Fs.SetLabel("/tmp/priv", DataLabel.Private);
        await sh.RunAsync("curl -s -d @/tmp/priv http://api.test/x");
        Assert.Equal(0, net.Sent);
        var label = Record(log[0])["labels"]![0]!;
        Assert.Equal(("api.test", "private", "refused"), ((string)label["sink"]!, (string)label["data"]!, (string)label["action"]!));
    }

    [Fact]
    public async Task LimitsCancellationAndHostileTextAreRecordedAsync()
    {
        var (sh, log) = Make(options: o => new ShellOptions { Audit = o.Audit, MaxLoopIterations = 100 });
        await sh.RunAsync("while :; do :; done");
        Assert.Equal("loop_iterations", (string)Record(log[0])["limit"]!);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sh.RunAsync("sleep 1", cts.Token));
        Assert.True((bool)Record(log[1])["cancelled"]!);
        Assert.Null(Record(log[1])["limit"]); // Each record has its own call's limit only.

        // Line breaks, non-ASCII and bidi characters never break the one-line, ASCII-only record.
        var (s2, log2) = Make(a => new AuditOptions { Sink = a.Sink, Key = a.Key, IncludeSensitiveData = true, Principal = "evil\n{\"seq\":1}‮" });
        await s2.RunAsync("echo 'line\nbreak é‮' " + new string('x', 20_000));
        Assert.DoesNotContain('\n', log2[0]);
        Assert.All(log2[0], c => Assert.InRange(c, ' ', '~'));
        Assert.True(((string)Record(log2[0])["command"]!).Length <= 4096);
        Assert.True(AuditLog.Verify(log2, s_key).IsValid);
        Assert.True(AuditLog.Verify(log.Concat(log2), s_key).IsValid);
    }

    [Fact]
    public async Task EffectListsAreCappedAsync()
    {
        var (sh, log) = Make(options: o => new ShellOptions { Audit = o.Audit, EffectApprover = (_, _) => ValueTask.FromResult(new EffectDecision(true)) });
        sh.RegisterTools("t", [new ToolSpec("drop", null, default) { RequiresApproval = true }], (_, _, _) => Task.FromResult(new ToolResult("")));
        await sh.RunAsync("for i in $(seq 100); do t drop > /dev/null; done");
        var rec = Record(log[0]);
        Assert.Equal(64, rec["effects"]!.AsArray().Count);
        Assert.Equal(36, (int)rec["effects_dropped"]!);
        Assert.Equal("tool", (string)rec["effects"]![0]!["kind"]!);
    }

    [Fact]
    public async Task WorstCaseRecordStaysSmallAsync()
    {
        // Review finding 1: characters JSON escapes six bytes each, in every URL of a full call, once made a 1.5 MB line
        // that Verify refused, which hid everything after it.
        var net = new Net();
        var (sh, log) = Make(options: o => new ShellOptions { Audit = o.Audit, EffectApprover = (_, _) => ValueTask.FromResult(new EffectDecision(false, new string('+', 600))) });
        sh.AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, ApprovalMethods = ["POST"], MaxRequestsPerCall = 200, Handler = net });
        await sh.RunAsync("p=$(printf '+%.0s' $(seq 3000)); for i in $(seq 70); do curl -s -X POST -d x \"http://api.test/$p\"; curl -s \"http://api.test/$p\" > /dev/null; done");
        Assert.True(log[0].Length < 128 * 1024, $"record is {log[0].Length} characters");
        var rec = Record(log[0]);
        Assert.True((int)rec["effects_dropped"]! > 0);
        Assert.True(AuditLog.Verify(log, s_key).IsValid);
    }

    [Fact]
    public async Task SinkFailureLeavesAGapAndCanStopTheShellAsync()
    {
        var log = new List<string>();
        var errors = new List<Exception>();
        bool down = false;
        var sh = new Shell(new ShellOptions
        {
            OnHostError = errors.Add,
            Audit = new AuditOptions { Key = s_key, StopOnSinkFailure = true, Sink = l => { if (down) { throw new InvalidOperationException("disk full"); } log.Add(l); } },
        });
        await sh.RunAsync("echo 1");
        down = true;
        await sh.RunAsync("echo 2 > /tmp/x");
        Assert.Single(errors);
        Assert.True(sh.Fs.Exists("/tmp/x"));

        var refused = await sh.RunAsync("echo 3 > /tmp/y");
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("audit log is unavailable", refused.Stderr);
        Assert.False(sh.Fs.Exists("/tmp/y"));

        down = false;
        var again = await sh.RunAsync("echo 4 > /tmp/y"); // Refused, but its record gets through, so the next call runs.
        Assert.Equal(1, again.ExitCode);
        Assert.True((bool)Record(log[^1])["refused"]!);
        Assert.Equal(0, (await sh.RunAsync("echo 5 > /tmp/y")).ExitCode);
        Assert.True(sh.Fs.Exists("/tmp/y"));

        var v = AuditLog.Verify(log, s_key);
        Assert.False(v.IsValid); // The records the sink lost show as a gap.
        Assert.Equal(2, v.FirstBadLine);
    }

    [Fact]
    public async Task FileStoreWorkIsRecordedAndStopsWithTheSinkAsync()
    {
        var log = new List<string>();
        bool down = false;
        var sh = new Shell(new ShellOptions
        {
            OnHostError = _ => { },
            Audit = new AuditOptions { Key = s_key, StopOnSinkFailure = true, Sink = l => { if (down) { throw new InvalidOperationException("disk full"); } log.Add(l); } },
        });
        var store = new Topwater.Agents.TopwaterFileStore(sh);
        await store.WriteAsync("notes/a.md", "hello");
        Assert.Equal("hello", await store.ReadAsync("notes/a.md"));
        await sh.RunAsync("true");

        Assert.Equal(3, log.Count);
        var write = Record(log[0]);
        Assert.Equal("file_store", (string?)write["tool"]);
        Assert.Equal(Sha("Write notes/a.md"), (string?)write["command_sha256"]);
        Assert.Equal(Sha("hello"), (string?)Record(log[1])["stdout_sha256"]);
        Assert.Null(Record(log[2])["tool"]);
        Assert.True(AuditLog.Verify(log, s_key).IsValid);

        down = true;
        await store.WriteAsync("notes/b.md", "x"); // Written, but its record was lost.
        await Assert.ThrowsAsync<System.IO.IOException>(() => store.WriteAsync("notes/c.md", "x"));
        Assert.True(sh.Fs.Exists(store.Root.TrimEnd('/') + "/notes/b.md"));
        Assert.False(sh.Fs.Exists(store.Root.TrimEnd('/') + "/notes/c.md"));
    }

    [Fact]
    public async Task ACallInsideACallGetsItsOwnRecordAsync()
    {
        Shell? sh = null;
        var net = new Net();
        var log = new List<string>();
        sh = new Shell(new ShellOptions
        {
            Audit = new AuditOptions { Sink = log.Add, Key = s_key },
            EffectApprover = async (_, _) =>
            {
                await sh!.RunAsync("true");
                return new EffectDecision(true);
            },
        }).AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, ApprovalMethods = ["POST"], Handler = net });
        await sh.RunAsync("curl -s -d x http://api.test/a");
        Assert.Equal(2, log.Count);
        Assert.Null(Record(log[0])["effects"]); // The inner call ("true").
        Assert.Single(Record(log[1])["effects"]!.AsArray());
        Assert.Single(Record(log[1])["web"]!.AsArray());
        Assert.True(AuditLog.Verify(log, s_key).IsValid);
    }

    [Fact]
    public void BadOptionsThrow()
    {
        Assert.Throws<ArgumentException>(() => new Shell(new ShellOptions { Audit = new AuditOptions { Sink = _ => { }, Key = new byte[8] } }));
        Assert.Throws<ArgumentException>(() => new Shell(new ShellOptions { Audit = new AuditOptions { Sink = null! } }));
    }

    [Fact]
    public void VerifierBoundsHostileInput()
    {
        Assert.Equal("line too long", AuditLog.Verify([new string('a', 2 << 20)]).Problem);
        Assert.Equal("no MAC", AuditLog.Verify(["{}"]).Problem);
        // Unkeyed, anyone can make the MAC fit, so the parser sees the body: deep nesting is refused, not followed.
        var body = "{\"v\":" + new string('[', 5000);
        Assert.Equal("not a record", AuditLog.Verify([body + ",\"mac\":\"" + Sha(body) + "\"}"]).Problem);
        Assert.True(AuditLog.Verify(["", "  "]).IsValid);
    }
}

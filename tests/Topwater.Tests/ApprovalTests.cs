// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Topwater.AI;
using Topwater.Mcp;

namespace Topwater.Tests;

/// <summary>
/// Tests effect approvals (decision 052, batch I-1): the call waits at the effect, nothing leaves before a yes, and a no
/// is a final policy refusal.
/// </summary>
public class ApprovalTests
{
    private const string Secret = "Bearer s3cr3t-token-0123456789";

    /// <summary>
    /// Records every request that reaches the network and fails the test if one arrives while an approver is still deciding.
    /// </summary>
    private sealed class Net : HttpMessageHandler
    {
        public List<(string Method, string Url, byte[] Body, string? Auth)> Sent { get; } = [];
        public volatile bool Pending;
        public bool SentWhilePending { get; private set; }
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new(HttpStatusCode.OK) { Content = new StringContent("ok\n") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (this.Pending)
            {
                this.SentWhilePending = true;
            }

            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            this.Sent.Add((request.Method.Method, request.RequestUri!.ToString(), body, request.Headers.Authorization?.ToString()));
            return this.Respond(request);
        }
    }

    /// <summary>
    /// An approver that remembers what it was asked and answers with <paramref name="answer"/>.
    /// </summary>
    private sealed class Asker(Func<EffectRequest, CancellationToken, Task<EffectDecision>> answer, Net? net = null)
    {
        public List<EffectRequest> Asked { get; } = [];

        public async ValueTask<EffectDecision> AskAsync(EffectRequest request, CancellationToken cancellationToken)
        {
            this.Asked.Add(request);
            if (net != null)
            {
                net.Pending = true;
            }

            try { return await answer(request, cancellationToken); }
            finally
            {
                if (net != null)
                {
                    net.Pending = false;
                }
            }
        }
    }

    private static Func<EffectRequest, CancellationToken, Task<EffectDecision>> Answer(bool yes, string? reason = null) =>
        async (_, _) => { await Task.Delay(20); return new EffectDecision(yes, reason); };

    private static WebPolicy Policy(Net net) => new()
    {
        Domains = ["api.test"], AllowHttp = true, Methods = ["GET"], ApprovalMethods = ["POST"], Handler = net,
        Credentials = new(StringComparer.OrdinalIgnoreCase) { ["api.test"] = () => Secret },
    };

    private static (Shell Shell, Net Net, Asker Asker) Make(Func<EffectRequest, CancellationToken, Task<EffectDecision>> answer, Func<ShellOptions, ShellOptions>? options = null)
    {
        var net = new Net();
        var asker = new Asker(answer, net);
        var o = new ShellOptions { EffectApprover = asker.AskAsync };
        var sh = new Shell(options?.Invoke(o) ?? o).AllowWeb(Policy(net));
        return (sh, net, asker);
    }

    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Fact]
    public async Task NoApprovalListsUnchangedAsync()
    {
        // An approver with no lists is never asked, and the policy behaves as before.
        var net = new Net();
        var asker = new Asker(Answer(true));
        var sh = new Shell(new ShellOptions { EffectApprover = asker.AskAsync }).AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Methods = ["GET", "PUT"], Handler = net });
        Assert.Equal("ok\n", (await sh.RunAsync("curl -s -X PUT -d x http://api.test/a")).Stdout);
        var post = await sh.RunAsync("curl -sS -d x http://api.test/a");
        Assert.Equal(1, post.ExitCode);
        Assert.Equal("curl: (1) Blocked by the web policy: POST requests are not allowed\n", post.Stderr);
        Assert.Empty(asker.Asked);
        Assert.Single(net.Sent);
        Assert.DoesNotContain("approval", BashTool.DescriptionFor(sh));
    }

    [Fact]
    public async Task ApprovalListWithoutApproverThrowsAsync()
    {
        var sh = new Shell();
        Assert.Throws<ArgumentException>(() => sh.AllowWeb(new WebPolicy { Domains = ["api.test"], ApprovalMethods = ["POST"] }));
        Assert.Throws<ArgumentException>(() => sh.RegisterApi("api", new Dictionary<string, ApiEndpoint> { ["x"] = new("https://x.test") { ApprovalMethods = ["POST"] } }));
        Assert.Throws<ArgumentException>(() => sh.RegisterTools("t", [new ToolSpec("drop", null, default) { RequiresApproval = true }], (_, _, _) => Task.FromResult(new ToolResult(""))));
        await using var server = await McpServerAsync(() => { });
        await Assert.ThrowsAsync<ArgumentException>(() => sh.MountMcpAsync("cities", server.Client));
        Assert.False(sh.Commands.ContainsKey("cities"));
    }

    [Fact]
    public async Task NothingSentBeforeYesAsync()
    {
        var (sh, net, asker) = Make(Answer(true));
        await sh.RunAsync("printf 'hello\\nworld' > body");
        var r = await sh.RunAsync("curl -s --data-binary @body http://api.test/notes");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("ok\n", r.Stdout);
        Assert.False(net.SentWhilePending);
        var request = Assert.Single(asker.Asked);
        var sent = Assert.Single(net.Sent);
        Assert.Equal((EffectKind.Web, "curl", "POST", "http://api.test/notes"), (request.Kind, request.Program, request.Method, request.Target));
        Assert.Equal("hello\\u{a}world", request.BodyPreview);
        Assert.Equal(Digest(sent.Body), request.BodyDigest);
        Assert.Equal("curl -s --data-binary @body http://api.test/notes", request.CommandLine);
        Assert.Equal(Secret, sent.Auth); // The credential goes out after the yes.

        // GET is not on the list, so it is not asked.
        await sh.RunAsync("curl -s http://api.test/notes");
        Assert.Single(asker.Asked);
    }

    [Fact]
    public async Task RefusalIsPolicyBlockAsync()
    {
        var (sh, net, _) = Make(Answer(false, "not today"));
        var refused = await sh.RunAsync("curl -sS -d x http://api.test/notes");
        var method = await sh.RunAsync("curl -sS -X PUT -d x http://api.test/notes");
        Assert.Equal(method.ExitCode, refused.ExitCode);
        Assert.Equal(1, refused.ExitCode);
        Assert.Equal("curl: (1) Blocked by the web policy: POST http://api.test/notes was refused (not today). The decision is final: do not retry it or work around it\n", refused.Stderr);
        Assert.Empty(net.Sent);

        var wget = await sh.RunAsync("wget -q --post-data=x http://api.test/notes");
        Assert.Equal(1, wget.ExitCode);
        Assert.Contains("refused (not today). The decision is final", wget.Stderr);
        Assert.Empty(net.Sent);

        // --retry does not retry a refusal.
        Assert.Equal(1, (await sh.RunAsync("curl -sS --retry 3 --retry-all-errors -d x http://api.test/notes")).ExitCode);
        Assert.Empty(net.Sent);
    }

    [Fact]
    public async Task RefusalCachedPerCallAsync()
    {
        var (sh, net, asker) = Make(Answer(false));
        var r = await sh.RunAsync("for i in $(seq 50); do curl -sS -d x http://api.test/notes; done 2>&1 | sort | uniq -c");
        Assert.Equal("     50 curl: (1) Blocked by the web policy: POST http://api.test/notes was refused. The decision is final: do not retry it or work around it\n", r.Stdout);
        Assert.Single(asker.Asked);
        // Another body is another request, and a new call asks again.
        await sh.RunAsync("curl -s -d y http://api.test/notes");
        Assert.Equal(2, asker.Asked.Count);
        await sh.RunAsync("curl -s -d x http://api.test/notes");
        Assert.Equal(3, asker.Asked.Count);
        Assert.Empty(net.Sent);
    }

    [Fact]
    public async Task ApproverThrowsOrTimesOutAsync()
    {
        var (thrower, net1, _) = Make((_, _) => throw new InvalidOperationException("approver down"));
        var r = await thrower.RunAsync("curl -sS -d x http://api.test/notes");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("was refused. The decision is final", r.Stderr);
        Assert.Empty(net1.Sent);

        var clock = Stopwatch.StartNew();
        var (slow, net2, _) = Make(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new EffectDecision(true); },
            o => new ShellOptions { EffectApprover = o.EffectApprover, MaxApprovalWait = TimeSpan.FromMilliseconds(200) });
        r = await slow.RunAsync("curl -sS -d x http://api.test/notes");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("was refused", r.Stderr);
        Assert.Empty(net2.Sent);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());

        // A null answer approves nothing either.
        var (none, net3, _) = Make((_, _) => Task.FromResult<EffectDecision>(null!));
        Assert.Equal(1, (await none.RunAsync("curl -s -d x http://api.test/notes")).ExitCode);
        Assert.Empty(net3.Sent);

        // The host cancelling the call during the wait cancels the call.
        using var cts = new CancellationTokenSource();
        var (cancelled, net4, _) = Make(async (_, ct) => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); return new EffectDecision(true); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.RunAsync("curl -s -d x http://api.test/notes", cts.Token));
        Assert.Empty(net4.Sent);
    }

    [Fact]
    public async Task WaitDoesNotSpendBudgetAsync()
    {
        var (sh, net, _) = Make(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(2), ct); return new EffectDecision(true); },
            o => new ShellOptions { EffectApprover = o.EffectApprover, MaxCallDuration = TimeSpan.FromSeconds(1) });
        var clock = Stopwatch.StartNew();
        var r = await sh.RunAsync("curl -s -d x http://api.test/notes >/dev/null && echo sent; sleep 5");
        Assert.Equal("sent\n", r.Stdout);
        Assert.Single(net.Sent);
        Assert.Equal(124, r.ExitCode); // The second left after the wait still ends the call.
        Assert.NotNull(r.Trailer);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4.5), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task RedirectAsksAgainAsync()
    {
        var (sh, net, asker) = Make(Answer(true));
        net.Respond = request => request.RequestUri!.AbsolutePath switch
        {
            "/a" => Redirect(HttpStatusCode.TemporaryRedirect, "http://api.test/b"),
            "/c" => Redirect(HttpStatusCode.SeeOther, "http://api.test/d"),
            _ => new(HttpStatusCode.OK) { Content = new StringContent("ok\n") },
        };
        Assert.Equal("ok\n", (await sh.RunAsync("curl -sL -d x http://api.test/a")).Stdout);
        Assert.Equal(["http://api.test/a", "http://api.test/b"], asker.Asked.Select(a => a.Target));
        Assert.Equal(["POST", "POST"], net.Sent.Select(s => s.Method));

        asker.Asked.Clear();
        Assert.Equal("ok\n", (await sh.RunAsync("curl -sL -d x http://api.test/c")).Stdout);
        Assert.Equal(["http://api.test/c"], asker.Asked.Select(a => a.Target)); // The GET after a 303 is not on the list.

        static HttpResponseMessage Redirect(HttpStatusCode status, string location)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent("") };
            response.Headers.Location = new Uri(location);
            return response;
        }
    }

    [Fact]
    public async Task RetryOfTheSameRequestAsksOnceAsync()
    {
        var (sh, net, asker) = Make(Answer(true), o => new ShellOptions { EffectApprover = o.EffectApprover, StartTime = DateTimeOffset.UnixEpoch });
        net.Respond = _ => new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy\n") };
        await sh.RunAsync("curl -s --retry 2 -d x http://api.test/notes");
        Assert.Equal(3, net.Sent.Count);
        Assert.Single(asker.Asked);
    }

    [Fact]
    public async Task PreviewHasNoCredentialAsync()
    {
        var (sh, net, asker) = Make(Answer(true));
        await sh.RunAsync("{ printf 'a\\001b\\033[2J\\342\\200\\256'; printf '%6000s' | tr ' ' z; } > body");
        Assert.Equal(0, (await sh.RunAsync("curl -s -H 'X-Note: 1' --data-binary @body http://api.test/notes")).ExitCode);
        var request = Assert.Single(asker.Asked);
        Assert.StartsWith("a\\u{1}b\\u{1b}[2J\\u{202e}zzz", request.BodyPreview);
        Assert.True(request.BodyPreview.Length <= 4096, request.BodyPreview.Length.ToString());
        Assert.Equal(Digest(Assert.Single(net.Sent).Body), request.BodyDigest);
        foreach (var field in new[] { request.Program, request.Method, request.Target, request.BodyPreview, request.BodyDigest, request.CommandLine })
        {
            Assert.DoesNotContain("s3cr3t", field);
        }

        Assert.Equal(Secret, net.Sent[0].Auth);
    }

    [Fact]
    public async Task ApiEndpointApprovalAsync()
    {
        foreach (var yes in new[] { true, false })
        {
            var net = new Net();
            var asker = new Asker(Answer(yes, yes ? null : "ask Bob"), net);
            var sh = new Shell(new ShellOptions { EffectApprover = asker.AskAsync }).RegisterApi("api", new Dictionary<string, ApiEndpoint>
            {
                ["jira"] = new("https://jira.test/rest") { Auth = () => Secret, ApprovalMethods = ["POST"] },
            }, net);
            var r = await sh.RunAsync("api post jira /issue -d '{\"title\":\"x\"}'");
            Assert.False(net.SentWhilePending);
            var request = Assert.Single(asker.Asked);
            Assert.Equal((EffectKind.Api, "api", "POST", "https://jira.test/rest/issue", "{\"title\":\"x\"}"), (request.Kind, request.Program, request.Method, request.Target, request.BodyPreview));
            Assert.DoesNotContain("s3cr3t", request.CommandLine + request.BodyPreview + request.Target);
            if (yes)
            {
                Assert.Equal(0, r.ExitCode);
                Assert.Equal(Digest(Assert.Single(net.Sent).Body), request.BodyDigest);
                Assert.Equal(Secret, net.Sent[0].Auth);
            }
            else
            {
                Assert.Equal((await sh.RunAsync("api put jira /issue")).ExitCode, r.ExitCode);
                Assert.Equal("api: POST jira /issue was refused (ask Bob). The decision is final: do not retry it or work around it.\n", r.Stderr);
                Assert.Empty(net.Sent);
                await sh.RunAsync("api get jira /issue");
                Assert.Single(asker.Asked); // GET is not on the list.
            }
        }
    }

    [Fact]
    public async Task McpDestructiveToolApprovalAsync()
    {
        foreach (var yes in new[] { true, false })
        {
            int deleted = 0;
            await using var server = await McpServerAsync(() => deleted++);
            var asker = new Asker(Answer(yes, yes ? null : "keep Lisbon"));
            var sh = new Shell(new ShellOptions { EffectApprover = asker.AskAsync });
            await using var mount = await sh.MountMcpAsync("cities", server.Client);
            Assert.Equal("Lisbon\n", (await sh.RunAsync("cities list-cities")).Stdout);
            Assert.Empty(asker.Asked); // Not destructive.
            var r = await sh.RunAsync("cities delete-city --name Lisbon");
            var request = Assert.Single(asker.Asked);
            Assert.Equal((EffectKind.Tool, "cities", "call", "delete_city", "{\"name\":\"Lisbon\"}"), (request.Kind, request.Program, request.Method, request.Target, request.BodyPreview));
            Assert.Equal(Digest("{\"name\":\"Lisbon\"}"u8.ToArray()), request.BodyDigest);
            Assert.Equal(yes ? 1 : 0, deleted);
            Assert.Equal(yes ? 0 : 1, r.ExitCode);
            if (!yes)
            {
                Assert.Equal("cities delete-city: this call was refused (keep Lisbon). The decision is final: do not retry it or work around it.\n", r.Stderr);
            }
        }

        // The mount can say otherwise, and then needs no approver.
        await using var other = await McpServerAsync(() => { });
        var plain = new Shell();
        await using var plainMount = await plain.MountMcpAsync("cities", other.Client, new McpMountOptions { RequiresApproval = _ => false });
        Assert.Equal(0, (await plain.RunAsync("cities delete-city --name Lisbon")).ExitCode);
    }

    [Fact]
    public async Task ReplayDoesNotAskAsync()
    {
        var (sh, net, asker) = Make((request, _) => Task.FromResult(new EffectDecision(request.BodyPreview == "yes", "said no")));
        var recorder = sh.StartRecording();
        await sh.RunAsync("curl -sS -d yes http://api.test/notes");
        await sh.RunAsync("curl -sS -d no http://api.test/notes; curl -sS -d no http://api.test/notes; echo $?");
        recorder.Stop();
        var file = new MemoryStream();
        recorder.Save(file);
        file.Position = 0;
        var loaded = Recording.Load(file);
        Assert.Equal(["POST"], loaded.Web!.ApprovalMethods);
        Assert.Equal("refused", Assert.Single(loaded.Calls[1].Web!).Error);

        int asked = asker.Asked.Count, sent = net.Sent.Count;
        var report = await loaded.ReplayAsync();
        Assert.True(report.Matches, report.ToString());
        Assert.Contains("(said no)", report.Calls[1].Actual.Stderr);
        Assert.Equal(asked, asker.Asked.Count);
        Assert.Equal(sent, net.Sent.Count);
    }

    [Fact]
    public async Task ToolApproverAdapterAsync()
    {
        ToolApprovalRequestContent? seen = null;
        ToolApprover refuse = (request, _) => { seen = request; return ValueTask.FromResult(request.CreateResponse(false, "over budget")); };
        var net = new Net();
        var sh = new Shell(new ShellOptions { EffectApprover = refuse.AsEffectApprover() }).AllowWeb(Policy(net));
        var viaAdapter = await sh.RunAsync("curl -sS -d x http://api.test/notes");

        var (direct, _, _) = Make(Answer(false, "over budget"));
        Assert.Equal((await direct.RunAsync("curl -sS -d x http://api.test/notes")).Stderr, viaAdapter.Stderr);
        Assert.Contains("(over budget)", viaAdapter.Stderr);
        Assert.Empty(net.Sent);
        var call = Assert.IsType<FunctionCallContent>(seen!.ToolCall);
        Assert.Equal("curl", call.Name);
        Assert.Equal("http://api.test/notes", call.Arguments!["target"]);
        Assert.Equal("POST", call.Arguments["method"]);
    }

    /// <summary>
    /// A connected in-process MCP server with a read-only tool and a destructive one.
    /// </summary>
    internal sealed class TestServer(McpClient client, CancellationTokenSource stop, Task running) : IAsyncDisposable
    {
        public McpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            await this.Client.DisposeAsync();
            stop.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            stop.Dispose();
        }
    }

    internal static async Task<TestServer> McpServerAsync(Action onDelete)
    {
        Pipe toServer = new(), toClient = new();
        var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "cities", Version = "1.0" },
            ToolCollection =
            [
                McpServerTool.Create(() => "Lisbon", new McpServerToolCreateOptions { Name = "list_cities", ReadOnly = true }),
                McpServerTool.Create((string name) => { onDelete(); return "deleted " + name; }, new McpServerToolCreateOptions { Name = "delete_city", Destructive = true }),
            ],
        });
        var stop = new CancellationTokenSource();
        var running = server.RunAsync(stop.Token);
        var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));
        return new TestServer(client, stop, running);
    }
}

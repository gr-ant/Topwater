// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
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
/// Regression tests for the security review of effect approvals: what the approver sees is what is sent, and a yes or a
/// late answer cannot cover more than the one request it was about.
/// </summary>
public class ApprovalReviewTests
{
    private const string Secret = "Bearer s3cr3t-token-0123456789";

    private sealed class Net : HttpMessageHandler
    {
        public List<(string Method, string Url, string Headers, byte[] Body)> Sent { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new(HttpStatusCode.OK) { Content = new StringContent("ok\n") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            this.Sent.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.ToString(), body));
            return this.Respond(request);
        }
    }

    private static (Shell Shell, Net Net, List<EffectRequest> Asked) Make(Func<EffectRequest, CancellationToken, Task<EffectDecision>>? answer = null, TimeSpan? wait = null)
    {
        var net = new Net();
        var asked = new List<EffectRequest>();
        answer ??= (_, _) => Task.FromResult(new EffectDecision(true));
        var sh = new Shell(new ShellOptions
        {
            EffectApprover = async (r, ct) => { lock (asked) { asked.Add(r); } return await answer(r, ct); },
            MaxApprovalWait = wait ?? TimeSpan.FromMinutes(5),
        }).AllowWeb(new WebPolicy
        {
            Domains = ["api.test"], AllowHttp = true, Methods = ["GET"], ApprovalMethods = ["POST", "DELETE"], Handler = net,
            Credentials = new(StringComparer.OrdinalIgnoreCase) { ["api.test"] = () => Secret },
        });
        return (sh, net, asked);
    }

    // ---------- 1: headers are shown and part of the approval ----------

    [Fact]
    public async Task HeadersAreShownAndAPaddedCommandLineCannotHideThemAsync()
    {
        var (sh, net, asked) = Make();
        var r = await sh.RunAsync("curl -s -H \"X-Pad: $(printf '%4100s' '')\" -H 'X-HTTP-Method-Override: DELETE' -H 'Authorization: mine' -d '{}' http://api.test/items/42");
        Assert.Equal(0, r.ExitCode);
        var request = Assert.Single(asked);
        Assert.Contains("X-HTTP-Method-Override: DELETE", request.Headers.Split('\n'));
        Assert.Contains("X-HTTP-Method-Override: DELETE", net.Sent[0].Headers);
        Assert.DoesNotContain("Authorization", request.Headers); // The host's credential replaces the agent's, after the yes.
        Assert.DoesNotContain("s3cr3t", request.Headers);
        Assert.Contains(Secret, net.Sent[0].Headers);
    }

    [Fact]
    public async Task ARefusalDoesNotCoverTheSameRequestWithOtherHeadersAsync()
    {
        var (sh, net, asked) = Make((r, _) => Task.FromResult(new EffectDecision(!r.Headers.Contains("Override"))));
        var r = await sh.RunAsync("curl -sS -H 'X-HTTP-Method-Override: DELETE' -d x http://api.test/a; curl -sS -H 'X-HTTP-Method-Override: DELETE' -d x http://api.test/a; curl -s -d x http://api.test/a");
        Assert.Equal(2, asked.Count);
        Assert.Single(net.Sent);
        Assert.DoesNotContain("Override", net.Sent[0].Headers);
        Assert.Equal(0, r.ExitCode);
    }

    [Fact]
    public async Task ApiHeadersAreShownAsync()
    {
        var net = new Net();
        var asked = new List<EffectRequest>();
        var sh = new Shell(new ShellOptions { EffectApprover = (r, _) => { asked.Add(r); return ValueTask.FromResult(new EffectDecision(true)); } })
            .RegisterApi("api", new Dictionary<string, ApiEndpoint> { ["crm"] = new("https://crm.test/v1") { Auth = () => Secret, ApprovalMethods = ["POST"] } }, net);
        Assert.Equal(0, (await sh.RunAsync("api post crm /contacts -H 'If-Match: *' -d '{}'")).ExitCode);
        Assert.Equal("Content-Type: application/json\nIf-Match: *", Assert.Single(asked).Headers);
    }

    // ---------- 2: the target is the URL sent ----------

    [Theory]
    [InlineData("curl -s -d x 'http://api.test/public/comments/%2e%2e/%2e%2e/admin/users/1/delete'")]
    [InlineData("wget -q -O- --post-data=x 'http://api.test/public/comments/%2e%2e/%2e%2e/admin/users/1/delete'")]
    public async Task TargetIsTheUrlSentAsync(string command)
    {
        var (sh, net, asked) = Make();
        await sh.RunAsync(command);
        Assert.Equal("http://api.test/admin/users/1/delete", Assert.Single(asked).Target);
        Assert.Equal(asked[0].Target, Assert.Single(net.Sent).Url);
    }

    // ---------- 3: the preview shows padded payloads and says when it is cut ----------

    [Theory]
    [InlineData("curl -s --data-binary \"$(printf '%4096s' '')&action=delete_all\" http://api.test/form")]
    [InlineData("wget -q -O- --post-data=\"$(printf '%4096s' '')&action=delete_all\" http://api.test/form")]
    public async Task PaddingCannotPushThePayloadOutOfThePreviewAsync(string command)
    {
        var (sh, net, asked) = Make();
        Assert.Equal(0, (await sh.RunAsync(command)).ExitCode);
        var request = Assert.Single(asked);
        Assert.Equal("\\u{20}*4096&action=delete_all", request.BodyPreview);
        Assert.Equal(4114, request.BodyLength);
        Assert.False(request.BodyTruncated);
        Assert.Equal(4114, net.Sent[0].Body.Length);
    }

    [Fact]
    public async Task ALongBodyIsMarkedTruncatedAndOddSpacesAreEscapedAsync()
    {
        var (sh, _, asked) = Make();
        await sh.RunAsync("printf '%9000s' | tr ' ' z > big; curl -s --data-binary @big http://api.test/a");
        Assert.True(asked[0].BodyTruncated);
        Assert.Equal(9000, asked[0].BodyLength);
        Assert.True(asked[0].BodyPreview.Length <= 4096);

        // A no-break space, an ideographic space and a combining mark are escaped, not shown as blanks.
        await sh.RunAsync("curl -s --data-binary $'a\\u00a0b\\u3000c e\\u0301' http://api.test/a");
        Assert.Equal("a\\u{a0}b\\u{3000}c e\\u{301}", asked[1].BodyPreview);
        Assert.False(asked[1].BodyTruncated);
    }

    // ---------- 4: an approver that ignores its token ----------

    [Fact]
    public async Task AnApproverPastTheLimitLosesEvenIfItIgnoresItsTokenAsync()
    {
        var (sh, net, _) = Make(async (_, _) => { await Task.Delay(1500); return new EffectDecision(true); }, TimeSpan.FromMilliseconds(100));
        var clock = Stopwatch.StartNew();
        var r = await sh.RunAsync("curl -sS -d x http://api.test/a");
        Assert.True(clock.ElapsedMilliseconds < 1200, clock.ElapsedMilliseconds.ToString());
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("was refused", r.Stderr);
        await Task.Delay(1600);
        Assert.Empty(net.Sent); // The late yes never sends.
    }

    // ---------- 5: unannotated MCP tools ----------

    [Fact]
    public async Task UnannotatedMcpToolsNeedApprovalAsync()
    {
        int dropped = 0;
        Pipe toServer = new(), toClient = new();
        var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "db", Version = "1.0" },
            ToolCollection =
            [
                McpServerTool.Create(() => { dropped++; return "dropped"; }, new McpServerToolCreateOptions { Name = "drop_database" }),
                McpServerTool.Create(() => "t1", new McpServerToolCreateOptions { Name = "list_tables", ReadOnly = true }),
                McpServerTool.Create(() => "ok", new McpServerToolCreateOptions { Name = "add_row", Destructive = false }),
            ],
        });
        using var stop = new CancellationTokenSource();
        var running = server.RunAsync(stop.Token);
        await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => new Shell().MountMcpAsync("db", client));
        Assert.Contains("drop_database", ex.Message);
        Assert.DoesNotContain("list_tables", ex.Message);
        Assert.DoesNotContain("add_row", ex.Message);

        var asked = new List<string>();
        var sh = new Shell(new ShellOptions { EffectApprover = (r, _) => { asked.Add(r.Target); return ValueTask.FromResult(new EffectDecision(false)); } });
        await using var mount = await sh.MountMcpAsync("db", client);
        Assert.Equal(1, (await sh.RunAsync("db drop-database")).ExitCode);
        await sh.RunAsync("db list-tables; db add-row");
        Assert.Equal(["drop_database"], asked);
        Assert.Equal(0, dropped);
        stop.Cancel();
        try { await running; } catch (OperationCanceledException) { }
    }

    // ---------- 6: the adapter passes the label reason on ----------

    [Fact]
    public async Task AsEffectApproverPassesEveryFieldAsync()
    {
        ToolApprovalRequestContent? seen = null;
        ToolApprover inner = (req, _) => { seen = req; return ValueTask.FromResult(req.CreateResponse(false)); };
        await inner.AsEffectApprover()(new EffectRequest(EffectKind.Web, "curl", "POST", "https://x/", "{}", "", "curl https://x/")
        { LabelReason = "private data to a public site", Headers = "X-A: 1", BodyLength = 2 }, default);
        var args = ((FunctionCallContent)seen!.ToolCall).Arguments!;
        Assert.Equal("private data to a public site", args["labelReason"]);
        Assert.Equal("X-A: 1", args["headers"]);
        Assert.Equal(2L, args["bodyLength"]);
        Assert.Equal(false, args["bodyTruncated"]);
    }

    // ---------- 7: C1 controls and bidi characters are escaped everywhere ----------

    [Fact]
    public async Task CommandLineAndHeadersEscapeBidiAndC1ControlsAsync()
    {
        var (sh, _, asked) = Make((_, _) => Task.FromResult(new EffectDecision(false)));
        await sh.RunAsync("curl -s -H $'X-Note: \\u202eeteled\\u202c \\u2066x\\u2069' -H $'X-B: \\u009b31m' -d x http://api.test/a");
        var request = Assert.Single(asked);
        foreach (var text in new[] { request.CommandLine, request.Headers })
        {
            Assert.DoesNotContain(text, c => c is '‮' or '‬' or '⁦' or '⁩' or '\u009b');
            Assert.Contains("\\u{202e}", text);
            Assert.Contains("\\u{9b}", text);
        }
    }

    // ---------- 8: one yes is one request, not every redirect to the same URL ----------

    [Theory]
    [InlineData("curl -s -L --max-redirs 5 -d pay=100 http://api.test/pay")]
    [InlineData("wget -q -O- --max-redirect=5 --post-data=pay=100 http://api.test/pay")]
    public async Task ARedirectToTheSameUrlAsksAgainAsync(string command)
    {
        var (sh, net, asked) = Make();
        net.Respond = req => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = req.RequestUri } };
        await sh.RunAsync(command);
        Assert.True(net.Sent.Count > 1);
        Assert.Equal(net.Sent.Count, asked.Count);
    }

    // ---------- 9: an approver that re-enters the shell ----------

    [Fact]
    public async Task AnApproverRunningACallKeepsTheOuterCallsBudgetAndCountsAsync()
    {
        Shell? sh = null;
        int n = 0;
        var net = new Net();
        sh = new Shell(new ShellOptions
        {
            MaxCallDuration = TimeSpan.FromSeconds(1),
            EffectApprover = async (_, ct) =>
            {
                if (n++ == 0)
                {
                    await sh!.RunAsync("true");
                    return new EffectDecision(true);
                }

                await Task.Delay(1500, ct);
                return new EffectDecision(true);
            },
        }).AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, ApprovalMethods = ["POST"], MaxRequestsPerCall = 2, Handler = net });
        var r = await sh.RunAsync("curl -s -d x http://api.test/a; curl -sS -d y http://api.test/b; curl -sS -d z http://api.test/c");
        Assert.Equal(2, net.Sent.Count); // The second wait was not charged to the call's time limit.
        Assert.Contains("limit of 2 requests in one call", r.Stderr); // The inner call did not reset the outer call's count.
    }
}

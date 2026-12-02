// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Mcp;
using Topwater.Mcp.Server;
using static Topwater.Tests.McpServerTests;

namespace Topwater.Tests;

/// <summary>
/// Hostile tests from the server's security review (docs/design/mcp-server-security-review.md); each names its finding.
/// </summary>
public class McpServerSecurityTests
{
    private static string Key(int i) => $"caller-{i}-secret-key-0123456789";

    private static Action<TopwaterServerOptions> Callers(int count, Action<TopwaterServerOptions>? more = null) => o =>
    {
        o.Authentication = TopwaterAuthentication.ApiKey;
        for (int i = 0; i < count; i++)
        {
            o.ApiKeys[$"c{i}"] = Hash(Key(i));
        }

        more?.Invoke(o);
    };

    private static readonly JsonElement s_object = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

    /// <summary>
    /// S1: callers whose approvals never come back hold their call slots for the whole approval wait. They may hold at most
    /// half the slots, so other callers still run.
    /// </summary>
    [Fact]
    public async Task ApprovalWaitsCannotStarveOtherCallersAsync()
    {
        const long Mb = 1L << 20;
        var asked = new ConcurrentQueue<string>();
        await using var server = await Server.StartAsync(Callers(5, o =>
        {
            // Each machine counts 4 MB; with five machines 4 x 10 MB of calls fit, so 4 slots.
            o.MemoryBudgetBytes = (5 * 4 + 40) * Mb;
            o.CallReserveBytes = 10 * Mb;
            // Long enough for the refused calls to give their slots back on a loaded 2-core runner before the victim runs.
            o.CallSlotWait = TimeSpan.FromSeconds(15);
            o.CreateOptions = p => new ShellOptions
            {
                MaxFileSystemBytes = Mb,
                MaxStringBytes = Mb,
                EffectApprover = async (r, ct) =>
                {
                    asked.Enqueue(p);
                    await Task.Delay(Timeout.Infinite, ct);
                    return new EffectDecision(true);
                },
            };
            o.ConfigureMachine = (m, ct) =>
            {
                m.Shell.RegisterTools("t", [new ToolSpec("drop", null, s_object) { RequiresApproval = true }], (_, _, _) => Task.FromResult(new ToolResult("dropped")));
                return Task.CompletedTask;
            };
        }));
        var clients = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => server.ClientAsync(Key(i))));
        try
        {
            foreach (var c in clients)
            {
                Assert.False((await RunAsync(c, "true")).IsError);
            }

            using var stop = new CancellationTokenSource();
            var waiting = clients.Take(4).Select(c => RunAsync(c, "t drop", stop.Token)).ToList();
            await TestHost.UntilAsync(() => asked.Count >= 2 && waiting.Count(t => t.IsCompleted) >= 2, "two approvals to wait and two calls to be refused");

            // Two approvals wait (half the slots); the other two were refused at once, without asking.
            Assert.Equal(2, asked.Count);
            var refused = await Task.WhenAll(waiting.Where(t => t.IsCompleted));
            Assert.Equal(2, refused.Length);
            Assert.All(refused, r => Assert.Contains("too many approvals", Text(r)));

            var victim = await RunAsync(clients[4], "echo still served");
            Assert.False(victim.IsError, Text(victim));
            Assert.Equal("still served", Text(victim).Trim());

            stop.Cancel();
            foreach (var t in waiting)
            {
                try
                {
                    await t;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
        finally
        {
            foreach (var c in clients)
            {
                await c.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// S2: commands nested as deep as a request body allows end with an error, not a stack overflow that ends the process.
    /// </summary>
    [Fact]
    public async Task DeeplyNestedCommandsDoNotTakeTheServerDownAsync()
    {
        await using var server = await Server.StartAsync(Callers(2));
        await using var attacker = await server.ClientAsync(Key(0));
        await using var other = await server.ClientAsync(Key(1));
        const int N = 60_000;
        string[] hostile =
        [
            "echo " + string.Concat(Enumerable.Repeat("$(", N)) + "x" + new string(')', N),
            new string('(', N) + "true" + new string(')', N),
            "echo $((" + new string('(', N) + "1" + new string(')', N) + "))",
            string.Concat(Enumerable.Repeat("{ ", N)) + "true;" + string.Concat(Enumerable.Repeat(" }", N)),
            string.Concat(Enumerable.Repeat("if true; then ", N / 2)) + "true" + string.Concat(Enumerable.Repeat("; fi", N / 2)),
            "echo " + string.Concat(Enumerable.Repeat("${x:-", N)) + "y" + new string('}', N),
            "[[ " + string.Concat(Enumerable.Repeat("( ", N)) + "a" + string.Concat(Enumerable.Repeat(" )", N)) + " ]]",
            "echo 1 | jq '" + new string('[', N) + "." + new string(']', N) + "'",
            "echo '" + new string('[', N) + new string(']', N) + "' | jq .",
        ];
        foreach (var command in hostile)
        {
            await RunAsync(attacker, command);
        }

        Assert.Equal("ok", Text(await RunAsync(other, "echo ok")).Trim());
    }

    /// <summary>
    /// S3: a body sent in chunks, with no Content-Length, is cut off at the limit too.
    /// </summary>
    [Fact]
    public async Task AChunkedBodyPastTheLimitIsRefusedAsync()
    {
        await using var server = await Server.StartAsync(Callers(1, o => o.MaxRequestBodyBytes = 64 * 1024));
        using var http = new HttpClient();
        var body = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"bash","arguments":{"command":"echo """ + new string('a', 200_000) + "\"}}}";
        var content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body)));
        content.Headers.ContentType = new("application/json");
        var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint) { Content = content };
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Add("X-Api-Key", Key(0));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        await using var client = await server.ClientAsync(Key(0));
        Assert.Equal("ok", Text(await RunAsync(client, "echo ok")).Trim());
    }

    /// <summary>
    /// S4: a destructive MCP tool mounted in setup without an approver fails that caller's setup; the model gets the plain
    /// refusal, the host the reason, and other callers are served.
    /// </summary>
    [Fact]
    public async Task ADestructiveMountWithoutAnApproverFailsOnlyThatSetupAsync()
    {
        await using var cities = await ApprovalTests.McpServerAsync(() => { });
        await using var server = await Server.StartAsync(Callers(2, o => o.ConfigureMachine = async (m, ct) =>
        {
            if (m.Principal == "key:c0")
            {
                await m.Shell.MountMcpAsync("cities", cities.Client, cancellationToken: ct);
            }
        }));
        await using var c0 = await server.ClientAsync(Key(0));
        await using var c1 = await server.ClientAsync(Key(1));
        var refused = await RunAsync(c0, "cities list-cities");
        Assert.True(refused.IsError);
        Assert.Equal(MachineRegistry.NotReady, Text(refused));
        Assert.Contains(server.Logs, l => l.Contains("delete_city", StringComparison.Ordinal));
        Assert.Equal("ok", Text(await RunAsync(c1, "echo ok")).Trim());
        Assert.Equal(1, server.Registry.Count);
    }

    /// <summary>
    /// S5: setup that never ends is cut off at <see cref="TopwaterServerOptions.ConfigureTimeout"/>; the caller is refused
    /// and nobody else waits for it.
    /// </summary>
    [Fact]
    public async Task SetupThatHangsIsCutOffAsync()
    {
        await using var server = await Server.StartAsync(Callers(2, o =>
        {
            o.ConfigureTimeout = TimeSpan.FromSeconds(1);
            o.ConfigureMachine = (m, ct) => m.Principal == "key:c0" ? Task.Delay(Timeout.Infinite, CancellationToken.None) : Task.CompletedTask;
        }));
        await using var c0 = await server.ClientAsync(Key(0));
        await using var c1 = await server.ClientAsync(Key(1));
        var hung = RunAsync(c0, "echo hi");
        Assert.Equal("ok", Text(await RunAsync(c1, "echo ok")).Trim());
        Assert.Equal(MachineRegistry.NotReady, Text(await hung));
    }

    /// <summary>
    /// S6: a machine that read private data is still private after it is evicted and loaded back from the store.
    /// </summary>
    [Fact]
    public async Task LabelsSurviveEvictionThroughTheStoreAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "topwater-store-" + Guid.NewGuid().ToString("N"));
        var shells = new ConcurrentQueue<Shell>();
        try
        {
            await using var server = await Server.StartAsync(Callers(1, o =>
            {
                o.IdleTimeout = TimeSpan.FromMilliseconds(100);
                o.Store = new FileShellStore(dir);
                o.CreateOptions = _ => new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.Enforce } };
                o.ConfigureMachine = (m, ct) =>
                {
                    shells.Enqueue(m.Shell);
                    if (!m.Restored)
                    {
                        m.Shell.Fs.WriteAllText("/tmp/salary", "100");
                        m.Shell.Fs.SetLabel("/tmp/salary", DataLabel.Private);
                    }

                    return Task.CompletedTask;
                };
            }));
            server.Registry.LoopPeriod = TimeSpan.FromHours(1);
            await using var client = await server.ClientAsync(Key(0));
            await RunAsync(client, "cat /tmp/salary");
            Assert.Equal(DataLabel.Private, shells.Last().SessionLabel);
            await Task.Delay(200);
            await server.Registry.TickAsync();
            Assert.Equal(0, server.Registry.Count);
            await RunAsync(client, "true");
            Assert.Equal(2, shells.Count);
            Assert.Equal(DataLabel.Private, shells.Last().SessionLabel);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// S11: the tenant and object id come from one signed-in identity, never mixed from several or taken from one that
    /// is not signed in.
    /// </summary>
    [Fact]
    public void AnEntraPrincipalComesFromOneSignedInIdentity()
    {
        var tenant = Guid.NewGuid();
        var mine = Guid.NewGuid();
        var victim = Guid.NewGuid();
        static ClaimsIdentity Identity(string? type, params (string Type, string Value)[] claims) =>
            new(claims.Select(c => new Claim(c.Type, c.Value)), type);

        // A claim from a second identity that nobody signed in (a header turned into claims, say) is not used.
        var lent = new ClaimsPrincipal(Identity(null, ("tid", tenant.ToString()), ("oid", victim.ToString())));
        lent.AddIdentity(Identity("Bearer", ("tid", tenant.ToString()), ("oid", mine.ToString())));
        Assert.Equal($"entra:{tenant}:{mine}", RequestGuard.PrincipalOf(lent, TopwaterAuthentication.Host));

        // Nor are a tenant from one identity and an object id from another.
        var mixed = new ClaimsPrincipal(Identity("Bearer", ("tid", tenant.ToString())));
        mixed.AddIdentity(Identity("Other", ("oid", victim.ToString())));
        Assert.Null(RequestGuard.PrincipalOf(mixed, TopwaterAuthentication.Host));
    }

    private sealed class FlakyStore(IShellStore inner) : IShellStore
    {
        public volatile bool Down;

        public ValueTask<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            this.Down ? throw new IOException("store unreachable") : inner.OpenReadAsync(key, cancellationToken);

        public ValueTask WriteAsync(string key, Func<Stream, CancellationToken, ValueTask> write, CancellationToken cancellationToken) =>
            this.Down ? throw new IOException("store unreachable") : inner.WriteAsync(key, write, cancellationToken);

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
    }

    /// <summary>
    /// S7: a store that cannot be read for a moment refuses the call instead of handing out a fresh machine that would
    /// later be saved over the caller's work.
    /// </summary>
    [Fact]
    public async Task AStoreThatCannotBeReadRefusesInsteadOfResettingAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "topwater-store-" + Guid.NewGuid().ToString("N"));
        var store = new FlakyStore(new FileShellStore(dir));
        try
        {
            await using var server = await Server.StartAsync(Callers(1, o =>
            {
                o.IdleTimeout = TimeSpan.FromMilliseconds(100);
                o.Store = store;
            }));
            server.Registry.LoopPeriod = TimeSpan.FromHours(1);
            await using var client = await server.ClientAsync(Key(0));
            await RunAsync(client, "echo kept > ~/notes");
            await Task.Delay(200);
            await server.Registry.TickAsync();
            Assert.Equal(0, server.Registry.Count);

            store.Down = true;
            Assert.Equal(MachineRegistry.NotReady, Text(await RunAsync(client, "cat ~/notes")));
            Assert.Contains(server.Logs, l => l.Contains("store unreachable", StringComparison.Ordinal));
            store.Down = false;
            Assert.Equal("kept", Text(await RunAsync(client, "cat ~/notes")).Trim());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

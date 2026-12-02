// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Topwater.Mcp.Server;

namespace Topwater.Tests;

/// <summary>
/// Tests Topwater.Mcp.Server over real HTTP on the loopback address, with the SDK's own client in both protocol eras.
/// </summary>
public class McpServerTests
{
    internal const string AliceKey = "alice-secret-key-0123456789";
    internal const string BobKey = "bob-secret-key-9876543210";

    internal static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    /// <summary>
    /// A server on 127.0.0.1 with a random port, collecting every log line.
    /// </summary>
    internal sealed class Server : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required Uri Endpoint { get; init; }
        public required ConcurrentQueue<string> Logs { get; init; }
        internal MachineRegistry Registry => this.App.Services.GetRequiredService<MachineRegistry>();

        public static async Task<Server> StartAsync(Action<TopwaterServerOptions> configure, string url = "http://127.0.0.1:0", Action<WebApplicationBuilder>? build = null)
        {
            var logs = new ConcurrentQueue<string>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls(url);
            builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(new CollectingLogger(logs));
            builder.Services.AddTopwaterMcpServer(configure);
            build?.Invoke(builder);
            var app = builder.Build();
            app.MapTopwaterMcp();
            await app.StartAsync();
            return new Server { App = app, Endpoint = new Uri(app.Urls.First() + "/mcp"), Logs = logs };
        }

        public Task<McpClient> ClientAsync(string? key = null, string? protocol = null)
        {
            var transport = new HttpClientTransportOptions { Endpoint = this.Endpoint, TransportMode = HttpTransportMode.StreamableHttp };
            if (key is not null)
            {
                transport.AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = key };
            }

            return McpClient.CreateAsync(new HttpClientTransport(transport), new McpClientOptions { ProtocolVersion = protocol });
        }

        public async ValueTask DisposeAsync()
        {
            await this.App.StopAsync();
            await this.App.DisposeAsync();
        }
    }

    internal sealed class CollectingLogger(ConcurrentQueue<string> logs) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Enqueue(formatter(state, exception) + " " + exception);
        public void Dispose() { }
    }

    internal static async Task<CallToolResult> RunAsync(McpClient client, string command, CancellationToken cancellationToken = default) =>
        await client.CallToolAsync("bash", new Dictionary<string, object?> { ["command"] = command }, cancellationToken: cancellationToken);

    internal static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private static Action<TopwaterServerOptions> Keys(Action<TopwaterServerOptions>? more = null) => o =>
    {
        o.Authentication = TopwaterAuthentication.ApiKey;
        o.ApiKeys["alice"] = Hash(AliceKey);
        o.ApiKeys["bob"] = Hash(BobKey);
        more?.Invoke(o);
    };

    private static async Task<HttpResponseMessage> PostAsync(Uri endpoint, Action<HttpRequestMessage>? change = null, string? body = null)
    {
        using var http = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body ?? """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        change?.Invoke(request);
        return await http.SendAsync(request);
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "topwater-store-" + Guid.NewGuid().ToString("N"));
        return dir;
    }

    [Fact]
    public async Task TwoPrincipalsNeverSeeEachOthersFilesAsync()
    {
        await using var server = await Server.StartAsync(Keys());
        await using var alice = await server.ClientAsync(AliceKey);
        await using var bob = await server.ClientAsync(BobKey);
        Assert.False((await RunAsync(alice, "echo alice-data > /tmp/f; whoami")).IsError);
        Assert.Contains("No such file", Text(await RunAsync(bob, "cat /tmp/f")));
        Assert.Contains("alice-data", Text(await RunAsync(alice, "cat /tmp/f")));
        Assert.Equal(2, server.Registry.Count);
    }

    [Fact]
    public async Task OldAndNewClientsReachTheSameMachineAsync()
    {
        await using var server = await Server.StartAsync(Keys());
        await using var newer = await server.ClientAsync(AliceKey, "2026-07-28");
        await using var older = await server.ClientAsync(AliceKey, "2025-11-25");
        Assert.Equal("2026-07-28", newer.NegotiatedProtocolVersion);
        Assert.Equal("2025-11-25", older.NegotiatedProtocolVersion);
        await RunAsync(newer, "echo shared > /tmp/s");
        Assert.Equal("shared", Text(await RunAsync(older, "cat /tmp/s")).Trim());
        Assert.Equal(1, server.Registry.Count);
    }

    [Fact]
    public async Task ApiKeysAreCheckedAndNeverLoggedAsync()
    {
        await using var server = await Server.StartAsync(Keys());
        var missing = await PostAsync(server.Endpoint);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        var wrong = await PostAsync(server.Endpoint, r => r.Headers.Add("X-Api-Key", "not-a-key"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var two = await PostAsync(server.Endpoint, r => r.Headers.Add("X-Api-Key", [AliceKey, AliceKey]));
        Assert.Equal(HttpStatusCode.Unauthorized, two.StatusCode);

        await using var client = await server.ClientAsync(AliceKey);
        Assert.Equal("agent", Text(await RunAsync(client, "whoami")).Trim());
        Assert.NotEmpty(server.Logs);
        // Nor are commands, even at the Trace level.
        Assert.DoesNotContain(server.Logs, l => l.Contains("whoami", StringComparison.Ordinal));
        var leak = server.Logs.FirstOrDefault(l => l.Contains(AliceKey, StringComparison.Ordinal) || l.Contains(Hash(AliceKey), StringComparison.Ordinal));
        Assert.True(leak is null, leak);
        Assert.Contains(server.Logs, l => l.Contains("shares one machine", StringComparison.Ordinal));
        // A key in the query string is not looked at.
        var query = await PostAsync(new Uri(server.Endpoint + "?api_key=" + AliceKey));
        Assert.Equal(HttpStatusCode.Unauthorized, query.StatusCode);
        // (ASP.NET Core's own request log then has it: that is why keys never go in URLs.)
    }

    [Fact]
    public async Task NoAuthenticationOffLoopbackDoesNotStartAsync()
    {
        var e = await Assert.ThrowsAnyAsync<Exception>(() => Server.StartAsync(_ => { }, "http://0.0.0.0:0"));
        Assert.Contains("not a loopback address", e.ToString());
    }

    [Fact]
    public async Task NoAuthenticationOnLoopbackServesTheLocalPrincipalAsync()
    {
        await using var server = await Server.StartAsync(_ => { });
        await using var client = await server.ClientAsync();
        Assert.Equal("hi", Text(await RunAsync(client, "echo hi")).Trim());
    }

    [Fact]
    public async Task ForeignOriginsAndHostsAreRefusedAsync()
    {
        await using var server = await Server.StartAsync(o => o.AllowedOrigins.Add("https://ok.example"));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(server.Endpoint, r => r.Headers.Add("Origin", "https://evil.example"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(server.Endpoint, r => r.Headers.Host = "evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(server.Endpoint, r => r.Headers.Host = "localhost.evil.example")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await PostAsync(server.Endpoint, r => r.Headers.Add("Origin", "https://ok.example"))).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await PostAsync(server.Endpoint, r => r.Headers.Host = "localhost")).StatusCode);
    }

    [Theory]
    [InlineData("10.1.2.3", "127.0.0.1")]
    [InlineData("127.0.0.1", "192.168.1.5")]
    [InlineData(null, "127.0.0.1")]
    public async Task EveryRequestWithoutAuthenticationMustBeLoopbackAsync(string? remote, string local)
    {
        var guard = new RequestGuard(new TopwaterServerOptions());
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remote is null ? null : IPAddress.Parse(remote);
        context.Connection.LocalIpAddress = IPAddress.Parse(local);
        context.Request.Host = new HostString("localhost");
        bool reached = false;
        await guard.InvokeAsync(context, _ => { reached = true; return Task.CompletedTask; });
        Assert.False(reached);
        Assert.Equal(403, context.Response.StatusCode);

        context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        context.Connection.LocalIpAddress = IPAddress.Loopback.MapToIPv6();
        context.Request.Host = new HostString("[::1]:5000");
        await guard.InvokeAsync(context, _ => { reached = true; return Task.CompletedTask; });
        Assert.True(reached);
    }

    [Theory]
    [InlineData("X-Forwarded-For", "203.0.113.7")]
    [InlineData("Forwarded", "for=203.0.113.7")]
    [InlineData("X-Real-IP", "203.0.113.7")]
    [InlineData("X-Forwarded-Host", "public.example")]
    public async Task WithoutAuthenticationAProxiedRequestIsRefusedAsync(string header, string value)
    {
        // A reverse proxy on the same computer (nginx sends Host: localhost:5000 by default) would otherwise put an
        // unauthenticated server on the internet.
        await using var server = await Server.StartAsync(_ => { });
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(server.Endpoint, r => r.Headers.Add(header, value))).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await PostAsync(server.Endpoint)).StatusCode);
    }

    [Fact]
    public async Task OversizedRequestsAndFloodsAreRefusedAsync()
    {
        await using var server = await Server.StartAsync(Keys(o => { o.MaxRequestBodyBytes = 1000; o.MaxRequestsPerSecond = 3; }));
        var big = await PostAsync(server.Endpoint, r => r.Headers.Add("X-Api-Key", AliceKey), "{\"pad\":\"" + new string('a', 5000) + "\"}");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        var statuses = new List<HttpStatusCode>();
        for (int i = 0; i < 6; i++)
        {
            statuses.Add((await PostAsync(server.Endpoint, r => r.Headers.Add("X-Api-Key", BobKey))).StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        // Another principal has its own allowance.
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await PostAsync(server.Endpoint, r => r.Headers.Add("X-Api-Key", AliceKey))).StatusCode);
    }

    [Fact]
    public async Task ConcurrentFirstCallsBuildOneMachineAsync()
    {
        await using var server = await Server.StartAsync(Keys(o =>
        {
            o.MaxRequestsPerSecond = 1000;
            o.MaxQueuedCallsPerMachine = 100;
            // A slow setup widens the window in which the other first calls arrive.
            o.ConfigureMachine = async (m, ct) => await Task.Delay(300, ct);
        }));
        var clients = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => server.ClientAsync(AliceKey)));
        var results = await Task.WhenAll(clients.Select((c, i) => RunAsync(c, $"echo {i} >> /tmp/log; echo ok")));
        Assert.All(results, r => Assert.Equal("ok", Text(r).Trim()));
        Assert.Equal(1, server.Registry.Loads);
        Assert.Equal("20", Text(await RunAsync(clients[0], "wc -l < /tmp/log")).Trim());
        foreach (var c in clients)
        {
            await c.DisposeAsync();
        }
    }

    [Fact]
    public async Task CapsEvictIdleMachinesAndNeverBusyOnesAsync()
    {
        await using var server = await Server.StartAsync(Keys(o =>
        {
            o.MaxMachines = 1;
            o.ApiKeys["carol"] = Hash("carol-key-000000000000");
        }));
        await using var alice = await server.ClientAsync(AliceKey);
        await using var bob = await server.ClientAsync(BobKey);
        await using var carol = await server.ClientAsync("carol-key-000000000000");
        await RunAsync(alice, "echo a > /tmp/a");
        // Alice's machine is idle, so Bob's takes its place.
        Assert.Equal("b", Text(await RunAsync(bob, "echo b")).Trim());
        Assert.Equal(1, server.Registry.Count);

        // Bob's machine is busy: Carol is refused, and Bob's call finishes on its machine.
        var running = RunAsync(bob, "sleep 2; echo done");
        await Task.Delay(500);
        var refused = await RunAsync(carol, "echo c");
        Assert.True(refused.IsError);
        Assert.Equal(MachineRegistry.AtCapacity, Text(refused));
        Assert.Equal("done", Text(await running).Trim());
    }

    [Fact]
    public async Task AMachineThatCannotFitEvictsNobodyAsync()
    {
        await using var server = await Server.StartAsync(Keys(o =>
        {
            o.MemoryBudgetBytes = 400L << 20;
            o.CreateOptions = p => new ShellOptions { MaxFileSystemBytes = p == "key:bob" ? 1L << 30 : 32L << 20, MaxStringBytes = 8L << 20 };
        }));
        await using var alice = await server.ClientAsync(AliceKey);
        await using var bob = await server.ClientAsync(BobKey);
        await RunAsync(alice, "echo a > /tmp/a");
        Assert.Equal(MachineRegistry.AtCapacity, Text(await RunAsync(bob, "echo b")));
        Assert.Equal("a", Text(await RunAsync(alice, "cat /tmp/a")).Trim());
        Assert.Equal(1, server.Registry.Loads);
    }

    [Fact]
    public async Task AMachineHasABoundedQueueAsync()
    {
        await using var server = await Server.StartAsync(Keys(o => o.MaxQueuedCallsPerMachine = 2));
        await using var client = await server.ClientAsync(AliceKey);

        // Build the machine first, so on a slow runner both calls below are running or queued before the third.
        await RunAsync(client, "true");
        var first = RunAsync(client, "sleep 3");
        var second = RunAsync(client, "sleep 2");
        await Task.Delay(1000);
        var third = await RunAsync(client, "echo late");
        Assert.True(third.IsError);
        Assert.Equal("this machine is already running 2 commands; wait for them to finish", Text(third));
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task AnEvictedMachineComesBackFromTheStoreOrSaysItWasResetAsync()
    {
        var dir = TempDir();
        try
        {
            foreach (var store in new[] { true, false })
            {
                await using var server = await Server.StartAsync(Keys(o =>
                {
                    o.IdleTimeout = TimeSpan.FromMilliseconds(100);
                    o.Store = store ? new FileShellStore(dir) : null;
                }));
                server.Registry.LoopPeriod = TimeSpan.FromHours(1);
                await using var client = await server.ClientAsync(AliceKey);
                await RunAsync(client, "echo kept > ~/notes; X=1");
                await Task.Delay(200);
                await server.Registry.TickAsync();
                Assert.Equal(0, server.Registry.Count);
                var back = Text(await RunAsync(client, "cat ~/notes"));
                if (store)
                {
                    Assert.Equal("kept", back.Trim());
                }
                else
                {
                    Assert.StartsWith(MachineRegistry.ResetLine + "\n", back);
                    Assert.Contains("No such file", back);
                }
                // The line is said once.
                Assert.DoesNotContain("reset", Text(await RunAsync(client, "true")));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// A store whose writes take a while, so a call can arrive while an eviction is saving.
    /// </summary>
    private sealed class SlowStore(IShellStore inner, TimeSpan delay) : IShellStore
    {
        public int Writes;
        public ValueTask<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) => inner.OpenReadAsync(key, cancellationToken);
        public async ValueTask WriteAsync(string key, Func<Stream, CancellationToken, ValueTask> write, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.Writes);
            await Task.Delay(delay, cancellationToken);
            await inner.WriteAsync(key, write, cancellationToken);
        }

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
    }

    [Fact]
    public async Task ACallDuringAnEvictionSaveKeepsTheMachineAsync()
    {
        var dir = TempDir();
        try
        {
            // A 5 s save, so the call below lands while the eviction is still saving even on a loaded 2-core runner.
            var store = new SlowStore(new FileShellStore(dir), TimeSpan.FromSeconds(5));
            await using var server = await Server.StartAsync(Keys(o =>
            {
                o.IdleTimeout = TimeSpan.FromMilliseconds(100);
                o.SaveInterval = TimeSpan.FromHours(1);
                o.Store = store;
            }));
            server.Registry.LoopPeriod = TimeSpan.FromHours(1);
            await using var client = await server.ClientAsync(AliceKey);
            await RunAsync(client, "echo one > /tmp/f");
            await Task.Delay(5500);   // the first save (right after the first call) is done
            await RunAsync(client, "echo two >> /tmp/f");
            await Task.Delay(200);
            var eviction = server.Registry.TickAsync();
            await Task.Delay(300);    // the eviction is saving
            Assert.Equal("one\ntwo\n", Text(await RunAsync(client, "cat /tmp/f")));
            await eviction;
            Assert.Equal(1, server.Registry.Count);
            Assert.Equal(1, server.Registry.Loads);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task SavesAreCoalescedAndAtMostOneIntervalBehindAsync()
    {
        var dir = TempDir();
        try
        {
            var store = new FileShellStore(dir);
            await using var server = await Server.StartAsync(Keys(o =>
            {
                o.Store = store;
                o.SaveInterval = TimeSpan.FromSeconds(1);
            }));
            var file = Path.Combine(dir, FileShellStore.KeyFor("key:alice") + ".topwater");
            await using var client = await server.ClientAsync(AliceKey);
            await RunAsync(client, "echo 1 > /tmp/n");
            await WaitForAsync(() => File.Exists(file));
            for (int i = 2; i <= 5; i++)
            {
                await RunAsync(client, $"echo {i} > /tmp/n");
            }

            // Not saved again yet: the last save was less than the interval ago.
            Assert.Equal("1\n", ReadSaved(file, "/tmp/n"));
            await Task.Delay(1500);
            Assert.Equal("5\n", ReadSaved(file, "/tmp/n"));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// A store that keeps every snapshot written, in order.
    /// </summary>
    private sealed class RecordingStore : IShellStore
    {
        public ConcurrentQueue<byte[]> Written { get; } = new();
        public ValueTask<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) => new((Stream?)null);
        public async ValueTask WriteAsync(string key, Func<Stream, CancellationToken, ValueTask> write, CancellationToken cancellationToken)
        {
            var buffer = new MemoryStream();
            await write(buffer, cancellationToken);
            this.Written.Enqueue(buffer.ToArray());
        }

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => default;
    }

    [Fact]
    public async Task ASaveWaitsForTheMachineInsteadOfInheritingTheCallsTurnAsync()
    {
        // A save scheduled at once (the last one was long enough ago) must still queue for the machine behind a call
        // that was already waiting; started from inside the call, it used to slip past and snapshot a busy shell.
        var store = new RecordingStore();
        await using var server = await Server.StartAsync(Keys(o =>
        {
            o.Store = store;
            o.SaveInterval = TimeSpan.Zero;
        }));
        await using var client = await server.ClientAsync(AliceKey);
        await RunAsync(client, "echo 0 > /tmp/a; echo 0 > /tmp/b");
        // The second call must reach the server while the first still sleeps; 1.5 s of sleep against 150 ms of delay
        // holds on a loaded 2-core runner (0.3 s did not: the second request arrived after the first had finished).
        for (int i = 1; i <= 4; i++)
        {
            var first = RunAsync(client, $"sleep 1.5; echo {i} > /tmp/a");
            await Task.Delay(150);
            await Task.WhenAll(first, RunAsync(client, $"echo {i} > /tmp/b"));
        }

        await Task.Delay(500);
        foreach (var bytes in store.Written)
        {
            var shell = new Shell();
            shell.Restore(ShellSnapshot.Load(new MemoryStream(bytes)));
            // The second call was queued before the first ended, so no save sees the first without the second.
            Assert.Equal(shell.Fs.ReadAllText("/tmp/a"), shell.Fs.ReadAllText("/tmp/b"));
        }
    }

    private static string ReadSaved(string file, string path)
    {
        using var stream = File.OpenRead(file);
        var shell = new Shell();
        shell.Restore(ShellSnapshot.Load(stream));
        return shell.Fs.ReadAllText(path);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task BadStoreFilesBecomeBadAndAResetMachineAsync()
    {
        var dir = TempDir();
        try
        {
            var store = new FileShellStore(dir);
            var key = FileShellStore.KeyFor("key:alice");
            var file = Path.Combine(dir, key + ".topwater");
            var errors = new ConcurrentQueue<Exception>();
            // A machine saved under larger limits: 10 MB of files, more than the server's 8 MB here.
            var large = new Shell(new ShellOptions { MaxFileSystemBytes = 128L << 20 });
            var made = await large.RunAsync("awk 'BEGIN { s = \"aaaaaaaaaa\"; for (i = 0; i < 7; i++) s = s s; for (i = 0; i < 8200; i++) print s }' > /tmp/big");
            Assert.True(large.Fs.UsedBytes >= 10L << 20, $"{large.Fs.UsedBytes} {made}");
            using (var f = File.Create(file))
            {
                large.Save(f);
            }

            foreach (var content in new byte[][] { [], Encoding.UTF8.GetBytes("PK not a zip"), File.ReadAllBytes(file) })
            {
                File.WriteAllBytes(file, content);
                await using var server = await Server.StartAsync(Keys(o =>
                {
                    o.Store = store;
                    o.CreateOptions = _ => new ShellOptions { MaxFileSystemBytes = 8L << 20, MaxStringBytes = 8L << 20, OnHostError = errors.Enqueue };
                }));
                await using var client = await server.ClientAsync(AliceKey);
                var text = Text(await RunAsync(client, "ls /tmp"));
                Assert.StartsWith(MachineRegistry.ResetLine, text);
                Assert.DoesNotContain("big", text);
                Assert.True(File.Exists(file + ".bad"));
                File.Delete(file + ".bad");
            }

            Assert.Equal(3, errors.Count);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TheStoreDirectoryIsTheServersOwn()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = TempDir();
        try
        {
            _ = new FileShellStore(dir);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
            File.SetUnixFileMode(dir, File.GetUnixFileMode(dir) | UnixFileMode.GroupWrite | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            Assert.Contains("chmod 700", Assert.Throws<InvalidOperationException>(() => new FileShellStore(dir)).Message);
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.Contains("cannot be written", Assert.Throws<InvalidOperationException>(() => new FileShellStore(dir)).Message);
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void StoreKeysCarryTheSchemeAndCannotCollide()
    {
        var keys = new[] { "local", "key:local", "key:a:b", "entra:a:b", "key:a", "key:a\0" }.Select(FileShellStore.KeyFor).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(keys, k => Assert.Matches("^[0-9a-f]{64}$", k));
        // A field boundary cannot be moved: the fields are length-prefixed, not joined.
        Assert.NotEqual(FileShellStore.KeyFor("ab"), FileShellStore.KeyFor("a" + "b" + "\0"));

        var store = new FileShellStore(TempDir());
        Assert.Throws<ArgumentException>(() => store.OpenReadAsync("../../etc/passwd", default).AsTask().GetAwaiter().GetResult());
        Assert.Throws<ArgumentException>(() => store.OpenReadAsync(new string('A', 64), default).AsTask().GetAwaiter().GetResult());
        Directory.Delete(store.Directory, true);

        static ClaimsPrincipal User(params (string Type, string Value)[] claims) => new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));
        var tid = Guid.NewGuid();
        var oid = Guid.NewGuid();
        Assert.Equal($"entra:{tid}:{oid}", RequestGuard.PrincipalOf(User(("tid", tid.ToString().ToUpperInvariant()), ("oid", oid.ToString())), TopwaterAuthentication.Host));
        Assert.Null(RequestGuard.PrincipalOf(User(("tid", "a:b"), ("oid", oid.ToString())), TopwaterAuthentication.Host));
        Assert.Null(RequestGuard.PrincipalOf(User(("oid", oid.ToString())), TopwaterAuthentication.Host));
        // A claim named like the server's own, from anywhere but the API key check, is not a principal.
        Assert.Null(RequestGuard.PrincipalOf(User((RequestGuard.PrincipalClaim, "key:alice")), TopwaterAuthentication.ApiKey));
    }

    [Fact]
    public void StorePruningKeepsRetentionAndSize()
    {
        var dir = TempDir();
        try
        {
            var store = new FileShellStore(dir) { Retention = TimeSpan.FromHours(24), MaxBytes = 250 };
            var now = DateTime.UtcNow;
            void Make(string name, int bytes, TimeSpan age)
            {
                var path = Path.Combine(dir, name);
                File.WriteAllBytes(path, new byte[bytes]);
                File.SetLastWriteTimeUtc(path, now - age);
            }
            Make(new string('a', 64) + ".topwater", 100, TimeSpan.FromHours(25));
            Make(new string('b', 64) + ".topwater", 100, TimeSpan.FromHours(3));
            Make(new string('c', 64) + ".topwater", 100, TimeSpan.FromHours(2));
            Make(new string('d', 64) + ".topwater", 100, TimeSpan.FromHours(1));
            Make("x.tmp", 10, TimeSpan.FromHours(2));
            store.Prune(now);
            Assert.Equal([new string('c', 64) + ".topwater", new string('d', 64) + ".topwater"], Directory.GetFiles(dir).Select(Path.GetFileName).Order().ToArray());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AStagedMountComesBackAfterEvictionAndOnEndSeesItAsync()
    {
        var dir = TempDir();
        try
        {
            var source = new MemorySource(new Dictionary<string, object?> { ["a.md"] = "original" });
            var ended = new ConcurrentQueue<int>();
            await using var server = await Server.StartAsync(Keys(o =>
            {
                o.Store = new FileShellStore(dir);
                o.IdleTimeout = TimeSpan.FromMilliseconds(100);
                o.ConfigureMachine = async (machine, ct) =>
                {
                    await machine.Shell.MountAsync("/mnt/docs", source, MountMode.Staged, ct);
                    machine.OnEnd(_ => { ended.Enqueue(machine.Shell.PendingChanges("/mnt/docs").Count); return Task.CompletedTask; });
                };
            }));
            server.Registry.LoopPeriod = TimeSpan.FromHours(1);
            await using var client = await server.ClientAsync(AliceKey);
            await RunAsync(client, "echo changed > /mnt/docs/a.md");
            await Task.Delay(200);
            await server.Registry.TickAsync();
            Assert.Equal([1], ended);
            Assert.Equal(0, server.Registry.Count);
            Assert.Equal("changed", Text(await RunAsync(client, "cat /mnt/docs/a.md")).Trim());
            Assert.Contains("a.md", Text(await RunAsync(client, "mount --changes")));
            // Never applied by the server.
            Assert.Equal("original", Encoding.UTF8.GetString((await source.ReadAsync("/a.md", 1000, default))));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task HostSetupFailuresReachOnHostErrorNotTheModelAsync()
    {
        var errors = new ConcurrentQueue<Exception>();
        int attempts = 0;
        await using var server = await Server.StartAsync(Keys(o =>
        {
            o.CreateOptions = _ => new ShellOptions { OnHostError = errors.Enqueue };
            o.ConfigureMachine = (m, ct) => Interlocked.Increment(ref attempts) == 1
                ? throw new InvalidOperationException("secret-token-abc at https://internal.example")
                : Task.CompletedTask;
        }));
        await using var client = await server.ClientAsync(AliceKey);
        var refused = await RunAsync(client, "echo hi");
        Assert.True(refused.IsError);
        Assert.Equal(MachineRegistry.NotReady, Text(refused));
        Assert.Contains(errors, e => e.Message.Contains("secret-token-abc", StringComparison.Ordinal));
        // The failed machine is not kept: the next call sets it up again.
        Assert.Equal("hi", Text(await RunAsync(client, "echo hi")).Trim());
    }

    [Fact]
    public async Task CreateOptionsMayNotShareAFileSystemAsync()
    {
        var shared = new VirtualFileSystem();
        await using var server = await Server.StartAsync(Keys(o => o.CreateOptions = _ => new ShellOptions { FileSystem = shared }));
        await using var client = await server.ClientAsync(AliceKey);
        Assert.Equal(MachineRegistry.NotReady, Text(await RunAsync(client, "echo hi")));
        Assert.Contains(server.Logs, l => l.Contains("must not set ShellOptions.FileSystem", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DescriptionsNeverOverclaimAsync()
    {
        await using (var plain = await Server.StartAsync(_ => { }))
        {
            await using var client = await plain.ClientAsync();
            var tool = Assert.Single(await client.ListToolsAsync());
            Assert.Equal(BashTool.NoProgramsDescription, tool.Description);
            Assert.Contains("cannot reach its real files, processes or network", client.ServerInfo?.Description ?? "");
            Assert.Equal(BashTool.InputSchemaJson.Replace(" ", "").Replace("\n", ""), tool.JsonSchema.GetRawText().Replace(" ", "").Replace("\n", ""));
        }

        await using (var configured = await Server.StartAsync(o => o.ConfigureMachine = (m, ct) => { m.Shell.AllowWeb(new WebPolicy { Domains = ["example.com"] }); return Task.CompletedTask; }))
        {
            await using var client = await configured.ClientAsync();
            var tool = Assert.Single(await client.ListToolsAsync());
            Assert.DoesNotContain("network access and package installation are not", tool.Description);
            Assert.Contains("only where this server's operator allowed it", tool.Description);
            Assert.Contains("Other programs on this machine are live interfaces", tool.Description);
            Assert.DoesNotContain("cannot reach", client.ServerInfo?.Description ?? "");
            Assert.Contains("act on real systems", client.ServerInfo?.Description ?? "");
        }
    }

    [Fact]
    public async Task AClientThatGoesAwayCancelsItsCallAsync()
    {
        await using var server = await Server.StartAsync(Keys());
        await using var client = await server.ClientAsync(AliceKey);
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(client, "sleep 99", cts.Token));
        }

        // The machine is free again long before the sleep would have ended.
        var started = DateTime.UtcNow;
        await using var again = await server.ClientAsync(AliceKey);
        Assert.Equal("free", Text(await RunAsync(again, "echo free")).Trim());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
    }

    /// <summary>
    /// Signs a request in as the Entra user named by its X-Test-User header (tenant/object), as Microsoft.Identity.Web
    /// would after checking a token.
    /// </summary>
    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (this.Request.Headers["X-Test-User"].ToString() is not { Length: > 0 } user)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var parts = user.Split('/');
            var claims = new List<Claim> { new("http://schemas.microsoft.com/identity/claims/tenantid", parts[0]) };
            if (parts.Length > 1)
            {
                claims.Add(new("oid", parts[1]));
            }

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), "Test")));
        }
    }

    [Fact]
    public async Task HostAuthenticationUsesTenantAndObjectIdsAsync()
    {
        await using var server = await Server.StartAsync(
            o => o.Authentication = TopwaterAuthentication.Host,
            "http://0.0.0.0:0",
            b => b.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", null));
        var endpoint = new Uri(server.Endpoint.ToString().Replace("0.0.0.0", "127.0.0.1"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(endpoint)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(endpoint, r => r.Headers.Add("X-Test-User", Guid.NewGuid().ToString()))).StatusCode);

        var tenant = Guid.NewGuid();
        async Task<McpClient> SignedInAsync(Guid user) => await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["X-Test-User"] = $"{tenant}/{user}" },
        }));
        await using var one = await SignedInAsync(Guid.NewGuid());
        await using var two = await SignedInAsync(Guid.NewGuid());
        await RunAsync(one, "echo mine > /tmp/m");
        Assert.Contains("No such file", Text(await RunAsync(two, "cat /tmp/m")));
        Assert.Equal(2, server.Registry.Count);
    }
}

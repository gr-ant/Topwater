// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using Xunit.Abstractions;

namespace Topwater.Tests;

/// <summary>
/// The memory gate of decision 049: the standalone server, in its own process under a 1 GB heap limit, survives 16
/// users running the docs/limits.md exhaustion recipes at once, and every call ends with a result or a refusal.
/// </summary>
/// <remarks>
/// It takes about a minute, so it runs alone. Linux only (it reads the peak from /proc).
/// </remarks>
[Collection(AloneCollection.Name)]
public class McpServerMemoryTests(ITestOutputHelper output)
{
    private const string Line = "l=$(printf '%01000d' 0)";
    private const string TenMegabytes = "awk 'BEGIN { s = \"aaaaaaaaaa\"; for (i = 0; i < 7; i++) s = s s; for (i = 0; i < 8200; i++) print s }'";

    internal static readonly string[] Recipes =
    [
        "x=a; while true; do x=$x$x; done",
        "awk 'BEGIN { s = \"a\"; while (1) s = s s }'",
        "echo a | sed ':a; s/.*/&&/; ba'",
        "jq -n '\"a\" | until(length > 100000000; . + .)'",
        "printf '%0999999999d' 1 | wc -c",
        "x=$(printf '%01000d' 0); y=${x//?/$x}; echo ${#y}",
        $"{Line}; echo {{1..10000}}$l | wc -c",
        $"{Line}; for ((i = 0; i < 1000000; i++)); do a[i]=$l; done",
        $"{Line}; while true; do echo $l >> ~/fill; done",
        "cp -r ~ /tmp/copy1; cp -r ~ /tmp/copy2",
        "cat ~/fill | wc -c; x=$(cat ~/fill); echo ${#x}",
        $"rm -rf ~/fill /tmp/copy*; {TenMegabytes} > /tmp/f; tar cf /tmp/a.tar /tmp/f; for i in 1 2 3 4; do mkdir -p /tmp/t$i; tar xf /tmp/a.tar -C /tmp/t$i; done",
        Nested("${x:-", "}", ""),
        Nested("${x:-", "}", "\""),
        Nested("${x#", "}", "\""),
        Nested("${x/a/", "}", ""),
        Nested("{a,", "b}", ""),
        Nested("@(a|", "b)", ""),
    ];

    private static string Nested(string open, string close, string quote) =>
        $"echo {quote}{string.Concat(Enumerable.Repeat(open, 60_000))}{string.Concat(Enumerable.Repeat(close, 60_000))}{quote} | wc -c";

    /// <summary>
    /// Runs the gate under a 1 GB heap limit, and under the 768 MB heap limit .NET sets itself in a 1 GB container, where the
    /// whole process must also stay under 1 GB.
    /// </summary>
    [Theory]
    [InlineData("0x40000000", 1280)]
    [InlineData("0x30000000", 1024)]
    public async Task SixteenHostileUsersFitInOneGigabyteAsync(string heapLimit, int maxMegabytes)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        const int Users = 16;
        using var server = StartServer(Users, out var endpoint, heapLimit);
        try
        {
            var outcomes = new ConcurrentBag<(int User, string Recipe, string Outcome, TimeSpan Took)>();
            var started = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, Users).Select(async u =>
            {
                await using var client = await ClientAsync(endpoint, u);
                foreach (var recipe in Recipes.Append("echo alive"))
                {
                    var took = Stopwatch.StartNew();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
                    var result = await McpServerTests.RunAsync(client, recipe, timeout.Token);
                    var text = McpServerTests.Text(result);
                    var last = text.TrimEnd().Split('\n')[^1];
                    var outcome = result.IsError == true ? text : last.StartsWith('[') && !last.StartsWith("[exit code", StringComparison.Ordinal) ? last : "ok";
                    outcomes.Add((u, recipe, outcome, took.Elapsed));
                }
            }));

            Assert.False(server.HasExited, "the server process died");
            foreach (var l in ServerLog.Where(l => l.Contains("Exception", StringComparison.Ordinal) || l.Contains("fail", StringComparison.Ordinal)).Take(20))
            {
                output.WriteLine(l);
            }

            long peak = PeakBytes(server.Id);
            output.WriteLine($"{Users} users, {outcomes.Count} calls in {started.Elapsed.TotalSeconds:F0} s; peak working set {peak >> 20} MB");
            foreach (var group in outcomes.GroupBy(o => o.Outcome.Split(':')[0]).OrderBy(g => g.Key))
            {
                output.WriteLine($"  {group.Count(),4}  {group.Key}");
            }

            Assert.Equal(Users * (Recipes.Length + 1), outcomes.Count);
            // A call that ran out of memory still ends with a result, but the next allocation to fail could be anywhere.
            Assert.DoesNotContain(ServerLog, l => l.Contains("OutOfMemoryException", StringComparison.Ordinal));
            Assert.DoesNotContain(outcomes, o => o.Outcome.StartsWith("An error occurred", StringComparison.Ordinal));
            Assert.True(peak < (long)maxMegabytes << 20, $"peak working set {peak >> 20} MB");
        }
        finally
        {
            server.Kill(entireProcessTree: true);
        }
    }

    /// <summary>
    /// Measures <see cref="Topwater.Mcp.Server.TopwaterServerOptions.CallReserveBytes"/>: each recipe in a fresh server
    /// process, after the recipes before it filled the machine, and how far the peak rose above the machine at rest. Set
    /// TOPWATER_MEASURE=1 to run it.
    /// </summary>
    [Fact]
    public async Task MeasureCallReserveAsync()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("TOPWATER_MEASURE") != "1")
        {
            return;
        }

        for (int r = 0; r < Recipes.Length; r++)
        {
            using var server = StartServer(1, out var endpoint);
            try
            {
                await using var client = await ClientAsync(endpoint, 0);
                foreach (var before in Recipes.Take(r))
                {
                    await McpServerTests.RunAsync(client, before);
                }

                await McpServerTests.RunAsync(client, "echo warm");
                // VmHWM cannot be reset, so the rise is read from the current working set before and the peak after.
                server.Refresh();
                long rest = server.WorkingSet64;
                long peakBefore = PeakBytes(server.Id);
                await McpServerTests.RunAsync(client, Recipes[r]);
                long peak = PeakBytes(server.Id);
                output.WriteLine($"{(peak > peakBefore ? (peak - rest) >> 20 : 0),5} MB above rest ({rest >> 20} MB)  {Recipes[r][..Math.Min(Recipes[r].Length, 120)]}");
            }
            finally
            {
                server.Kill(entireProcessTree: true);
            }
        }
    }

    internal static Process StartServer(int users, out Uri endpoint, string heapLimit = "0x40000000")
    {
        var bin = AppContext.BaseDirectory;   // tests/Topwater.Tests/bin/<Configuration>/net10.0/
        var configuration = new DirectoryInfo(Path.TrimEndingDirectorySeparator(bin)).Parent!.Name;
        var root = Path.GetFullPath(Path.Combine(bin, "..", "..", "..", "..", ".."));
        var dll = Path.Combine(root, "examples", "McpServer", "bin", configuration, "net10.0", "McpServer.dll");
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));
        var start = new ProcessStartInfo(dotnet, [dll]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["DOTNET_GCHeapHardLimit"] = heapLimit;
        start.Environment["Topwater__Authentication"] = "ApiKey";
        start.Environment["Topwater__MaxRequestsPerSecond"] = "100";
        for (int u = 0; u < users; u++)
        {
            start.Environment[$"Topwater__ApiKeys__user{u}"] = McpServerTests.Hash(Key(u));
        }

        ServerLog.Clear();
        var process = Process.Start(start)!;
        var errors = new ConcurrentQueue<string>();
        process.ErrorDataReceived += (_, e) => errors.Enqueue(e.Data ?? "");
        process.BeginErrorReadLine();
        var listening = new Regex(@"Now listening on: (http://\S+)");
        while (process.StandardOutput.ReadLine() is { } line)
        {
            if (listening.Match(line) is { Success: true } m)
            {
                endpoint = new Uri(m.Groups[1].Value + "/mcp");
                // Keeps reading, so the server never blocks on a full pipe.
                _ = Task.Run(() =>
                {
                    while (process.StandardOutput.ReadLine() is { } more)
                    {
                        ServerLog.Enqueue(more);
                    }
                });
                return process;
            }
        }

        process.WaitForExit();
        throw new InvalidOperationException($"the server did not start ({dotnet} {dll}): " + string.Join("\n", errors));
    }

    /// <summary>
    /// Gets what the last server started wrote to its standard output.
    /// </summary>
    internal static ConcurrentQueue<string> ServerLog { get; } = new();

    internal static string Key(int user) => $"memory-test-key-{user:D4}-0123456789";

    internal static Task<McpClient> ClientAsync(Uri endpoint, int user) => McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
    {
        Endpoint = endpoint,
        TransportMode = HttpTransportMode.StreamableHttp,
        AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = Key(user) },
    }));

    /// <summary>
    /// Reads the process's peak resident set (VmHWM).
    /// </summary>
    internal static long PeakBytes(int pid)
    {
        var line = File.ReadLines($"/proc/{pid}/status").First(l => l.StartsWith("VmHWM:", StringComparison.Ordinal));
        return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Topwater.PowerShell;
using Topwater.Python;

namespace Topwater.Tests;

/// <summary>
/// One hostile script for <see cref="BudgetProbe"/>: run under the tiny limits, with <paramref name="Seconds"/> as the call limit.
/// </summary>
public sealed record ProbeCase(string Id, string Script, double Seconds = 0.5);

/// <summary>
/// What one case did in the child: its exit code, time, how far the managed heap rose above where it started, and why it failed.
/// </summary>
public sealed record ProbeResult(string Id, int Exit, long Ms, long PeakMb, string? Failure, string Tail);

/// <summary>
/// Runs scripts under tiny limits in a child process whose heap is capped (DOTNET_GCHeapHardLimit), so a code path that
/// charges no budget shows up as a crash, a host error, a heap rise or a call that outlives its limit, instead of passing
/// on a big test machine. The budget-invariant theory and the grammar fuzzer both use it.
/// </summary>
/// <remarks>
/// The child is this test assembly itself (<c>dotnet Topwater.Tests.dll budget-probe</c>): it reads one <see cref="ProbeCase"/>
/// per line on stdin and writes "&gt; id" before each case and its <see cref="ProbeResult"/> after, so a case that kills the
/// process is the one started and never finished. The parent starts a new child for the cases after it.
/// </remarks>
public static class BudgetProbe
{
    /// <summary>The child's managed heap cap.</summary>
    public const long HeapCap = 512L << 20;
    /// <summary>
    /// A case whose managed heap, measured after each garbage collection, rises more than this above its start fails: the
    /// limits allow a few MB held at once. Garbage is not counted: past this, a full collection checks what is really held.
    /// </summary>
    public const long PeakLimitMb = 200;
    /// <summary>How long past its call limit a case may take before it counts as a runaway.</summary>
    public const double GraceSeconds = 10;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] s_big = Lines(10 << 20);
    private static readonly byte[] s_f = Lines(1 << 20);

    // Lines of 25 a's with no b: food for a catastrophic pattern, and a valid command name, number-free word and key.
    private static byte[] Lines(int bytes) => Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(new string('a', 25) + "\n", bytes / 26)));

    /// <summary>
    /// The child's entry point; the test assembly has no other (GenerateProgramFile is off).
    /// </summary>
    /// <param name="args">"budget-probe" to read cases from stdin.</param>
    /// <returns>The process exit code.</returns>
    public static int Main(string[] args)
    {
        if (args is not ["budget-probe"])
        {
            Console.Error.WriteLine("usage: Topwater.Tests budget-probe < cases.jsonl");
            return 2;
        }

        Console.OutputEncoding = Encoding.UTF8;
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        while (Console.In.ReadLine() is { } line)
        {
            var c = JsonSerializer.Deserialize<ProbeCase>(line, s_json)!;
            stdout.WriteLine("> " + c.Id);
            var r = Run(c, out bool hung);
            stdout.WriteLine(JsonSerializer.Serialize(r, s_json));
            if (hung)
            {
                return 3; // the runaway call still holds a thread; the parent starts a fresh child for the rest
            }
        }

        return 0;
    }

    /// <summary>
    /// Builds the shell a case runs in: tiny limits, every opt-in program, and the big files when the script names /data/.
    /// </summary>
    internal static Shell NewShell(ProbeCase c, ConcurrentQueue<Exception> hostErrors)
    {
        var sh = new Shell(new ShellOptions
        {
            MaxStringBytes = 64 << 10,
            MaxFileSystemBytes = 1 << 20,
            MaxCallDuration = TimeSpan.FromSeconds(c.Seconds),
            OnHostError = hostErrors.Enqueue,
        });
        sh.RegisterPython().AddSqlite().RegisterPowerShell();
        if (c.Script.Contains("/data/", StringComparison.Ordinal))
        {
            // the host's own writes are never refused, so the files can be far past the agent's 1 MB disk
            sh.Fs.CreateDirectory("/data");
            sh.Fs.WriteAllBytes("/data/big", s_big);
            sh.Fs.WriteAllBytes("/data/f", s_f);
        }

        return sh;
    }

    private static ProbeResult Run(ProbeCase c, out bool hung)
    {
        hung = false;
        var hostErrors = new ConcurrentQueue<Exception>();
        Shell sh;
        try
        {
            sh = NewShell(c, hostErrors);
            sh.RunAsync("mkdir -p /tmp/w && cd /tmp/w").GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            return new(c.Id, -1, 0, 0, "setup threw " + e.GetType().Name + ": " + e.Message, "");
        }

        GC.Collect();
        long start = Retained(), peak = start;
        using var done = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                long now = Retained();
                if (now - start > PeakLimitMb << 20)
                {
                    // past the limit after a young collection: a full one tells what is really held from old garbage
                    GC.Collect();
                    now = Retained();
                }

                peak = Math.Max(peak, now);
                await Task.Delay(5).ConfigureAwait(false);
            }
        });
        var watch = Stopwatch.StartNew();
        var run = Task.Run(() => sh.RunAsync(c.Script));
        string? failure = null;
        int exit = -1;
        string tail = "";
        if (!run.Wait(TimeSpan.FromSeconds(c.Seconds + (3 * GraceSeconds))))
        {
            hung = true;
            failure = $"hung: still running after {watch.Elapsed.TotalSeconds:F0} s";
        }
        else if (run.IsFaulted)
        {
            failure = "threw " + run.Exception!.InnerException!.GetType().Name + ": " + run.Exception.InnerException.Message;
        }
        else
        {
            var r = run.Result;
            exit = r.ExitCode;
            var output = r.ToToolOutput();
            tail = output[Math.Max(0, output.Length - 300)..];
        }

        long ms = watch.ElapsedMilliseconds;
        done.Cancel();
        sampler.Wait();
        long peakMb = (peak - start) >> 20;
        if (failure == null && hostErrors.TryPeek(out var host))
        {
            failure = "host error " + host.GetType().Name + ": " + host.Message;
        }

        if (failure == null && ms > (c.Seconds + GraceSeconds) * 1000)
        {
            failure = $"ran {ms} ms against a {c.Seconds} s call limit";
        }

        if (failure == null && peakMb > PeakLimitMb)
        {
            failure = $"managed heap rose {peakMb} MB";
        }

        return new(c.Id, exit, ms, peakMb, failure, tail);
    }

    // The heap as the last collection left it: what the case held, without its garbage.
    private static long Retained()
    {
        var info = GC.GetGCMemoryInfo();
        return info.HeapSizeBytes - info.FragmentedBytes;
    }

    /// <summary>
    /// Runs <paramref name="cases"/> in <paramref name="workers"/> capped child processes, restarting a child after one dies.
    /// </summary>
    /// <returns>One result per case, in no particular order; a case that killed its child has a "crashed" failure.</returns>
    public static List<ProbeResult> RunInChildren(IReadOnlyList<ProbeCase> cases, int workers)
    {
        // TOPWATER_PROBE_ONLY (a regex over case ids) narrows a run while fixing; TOPWATER_PROBE_LOG gets every result.
        if (Environment.GetEnvironmentVariable("TOPWATER_PROBE_ONLY") is { Length: > 0 } only)
        {
            cases = [.. cases.Where(c => System.Text.RegularExpressions.Regex.IsMatch(c.Id, only))];
        }

        var results = new ConcurrentBag<ProbeResult>();
        var parts = Enumerable.Range(0, workers).Select(w => cases.Where((_, i) => i % workers == w).ToList()).ToList();
        Parallel.ForEach(parts, new ParallelOptions { MaxDegreeOfParallelism = workers }, part =>
        {
            int next = 0;
            while (next < part.Count)
            {
                next = RunChild(part, next, results);
            }
        });
        if (Environment.GetEnvironmentVariable("TOPWATER_PROBE_LOG") is { Length: > 0 } log)
        {
            File.AppendAllLines(log, results.Select(r => JsonSerializer.Serialize(r, s_json)));
        }

        return [.. results];
    }

    // Runs part[from..] in one child; returns where the next child must start.
    private static int RunChild(List<ProbeCase> part, int from, ConcurrentBag<ProbeResult> results)
    {
        var bin = AppContext.BaseDirectory;
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));
        var start = new ProcessStartInfo(dotnet, [Path.Combine(bin, "Topwater.Tests.dll"), "budget-probe"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x" + HeapCap.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["DOTNET_gcServer"] = "0";
        using var child = Process.Start(start)!;
        var stderr = new StringBuilder();
        child.ErrorDataReceived += (_, e) =>
        {
            lock (stderr)
            {
                stderr.AppendLine(e.Data);
            }
        };
        child.BeginErrorReadLine();
        _ = Task.Run(() =>
        {
            try
            {
                foreach (var c in part.Skip(from))
                {
                    child.StandardInput.WriteLine(JsonSerializer.Serialize(c, s_json));
                }

                child.StandardInput.Close();
            }
            catch (IOException)
            {
                // the child died; the reader below names the case
            }
        });
        int next = from;
        string? started = null;
        while (child.StandardOutput.ReadLine() is { } line)
        {
            if (line.StartsWith("> ", StringComparison.Ordinal))
            {
                started = line[2..];
            }
            else if (line.StartsWith('{'))
            {
                results.Add(JsonSerializer.Deserialize<ProbeResult>(line, s_json)!);
                started = null;
                next++;
            }
        }

        child.WaitForExit();
        if (started != null)
        {
            string why;
            lock (stderr)
            {
                why = stderr.ToString();
            }

            results.Add(new(started, -1, 0, 0, $"crashed the process (exit {child.ExitCode}): {why[..Math.Min(why.Length, 300)].Trim()}", ""));
            next++;
        }
        else if (next < part.Count && child.ExitCode != 3)
        {
            throw new InvalidOperationException($"the probe child exited {child.ExitCode} between cases: {stderr}");
        }

        return next;
    }
}

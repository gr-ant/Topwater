// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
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
/// Tests output overflow (decision 060, TW010): a stream the tool output cuts is saved to a capped ring under /tmp/.output,
/// and acceptance criteria O1-O6, with hostile cases.
/// </summary>
public class OutputOverflowTests
{
    private const string Big = "seq 1 20000"; // 108,894 characters of stdout.
    private const string BigErr = "seq 1 2000 >&2"; // 8,893 characters of stderr.

    private sealed class Net : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok\n") });
        }
    }

    private static Shell On(OutputOverflowOptions? overflow = null, Func<ShellOptions, ShellOptions>? more = null)
    {
        var o = new ShellOptions { OutputOverflow = overflow ?? new OutputOverflowOptions() };
        return new Shell(more?.Invoke(o) ?? o);
    }

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static string[] Ring(Shell sh) => sh.Fs.IsDirectory(Shell.OverflowDir) ? [.. sh.Fs.List(Shell.OverflowDir).Order(StringComparer.Ordinal)] : [];

    // ---------- O1: off is byte-identical ----------

    [Fact]
    public async Task OffShowsTheOldTextDescriptionSnapshotAndAuditAsync()
    {
        var log = new List<string>();
        var sh = new Shell(new ShellOptions { Audit = new AuditOptions { Sink = log.Add } });
        Assert.Equal(BashTool.Description, BashTool.DescriptionFor(sh));

        var text = await BashTool.ExecuteAsync(sh, Big);
        Assert.Equal(30_000 + "\n... [output truncated, 78894 more characters]\n".Length, text.Length);
        Assert.EndsWith("\n... [output truncated, 78894 more characters]\n", text);
        var err = await BashTool.ExecuteAsync(sh, BigErr);
        Assert.EndsWith("\n... [output truncated, 3893 more characters]\n", err);
        Assert.False(sh.Fs.Exists(Shell.OverflowDir));

        var r = await sh.RunAsync(Big);
        Assert.Equal(r.ToToolOutput(), r.ToShownText());
        Assert.Equal(Sha(r.ToToolOutput()), JsonNode.Parse(log[^1])!["tool_output_sha256"]!.GetValue<string>());
        Assert.Equal(Sha(text), JsonNode.Parse(log[0])!["tool_output_sha256"]!.GetValue<string>());

        // Off, /tmp/.output is an ordinary directory: snapshots, forks and recordings keep it.
        await sh.RunAsync("mkdir /tmp/.output && echo mine > /tmp/.output/keep");
        Assert.True(sh.Fork().Fs.IsFile("/tmp/.output/keep"));
        var copy = new Shell();
        copy.Restore(sh.Snapshot());
        Assert.Equal("mine\n", copy.Fs.ReadAllText("/tmp/.output/keep"));
        using var rec = sh.StartRecording();
        await sh.RunAsync("echo again > /tmp/.output/keep");
        Assert.Contains("/tmp/.output/keep", rec.Recording.Calls[0].Files!);
    }

    // ---------- O2: a cut stream is saved, and named ----------

    [Fact]
    public async Task CutStdoutIsSavedInFullAndNamedAsync()
    {
        var sh = On();
        Assert.EndsWith(" Output longer than the tool shows is saved in full under `/tmp/.output/`; the cut note names the file, so read it with `head`, `grep` or `sed` instead of running the command again.", BashTool.DescriptionFor(sh));

        var full = (await new Shell().RunAsync(Big)).Stdout;
        var text = await BashTool.ExecuteAsync(sh, Big);
        Assert.StartsWith(full[..30_000], text);
        Assert.EndsWith("\n... [output truncated, 78894 more characters; all 108894 bytes are in /tmp/.output/1.out: read it with head, grep or sed instead of running the command again]\n", text);
        Assert.Equal(full, sh.Fs.ReadAllText("/tmp/.output/1.out"));
        Assert.Equal(full, (await sh.RunAsync("cat /tmp/.output/1.out")).Stdout);
        Assert.Equal("108894\n", (await sh.RunAsync("wc -c < /tmp/.output/1.out")).Stdout);
    }

    [Fact]
    public async Task CutStderrIsSavedAndShortStreamsAreNotAsync()
    {
        var sh = On();
        var text = await BashTool.ExecuteAsync(sh, Big + "; " + BigErr + "; exit 3");
        Assert.Contains("all 108894 bytes are in /tmp/.output/1.out", text);
        Assert.Contains("\n... [output truncated, 3893 more characters; all 8893 bytes are in /tmp/.output/2.err: read it with head, grep or sed instead of running the command again]\n", text);
        Assert.EndsWith("[exit code 3]", text);
        Assert.Equal((await new Shell().RunAsync(BigErr)).Stderr, sh.Fs.ReadAllText("/tmp/.output/2.err"));

        // Output that isn't cut writes nothing, even when it is close to the limit.
        Assert.Equal(["1.out", "2.err"], Ring(sh));
        var exact = await sh.RunAsync("head -c 30000 /tmp/.output/1.out; head -c 5000 /tmp/.output/2.err >&2");
        Assert.Equal(30_000, exact.Stdout.Length);
        Assert.Equal(exact.ToToolOutput(), exact.ToShownText());
        await sh.RunAsync("echo hi");
        Assert.Equal(["1.out", "2.err"], Ring(sh));
    }

    // ---------- O3: bounded, counted, and a full disk falls back ----------

    [Fact]
    public async Task RingKeepsTheNewestAndCutsLongStreamsAsync()
    {
        var sh = On(new OutputOverflowOptions { Keep = 2, MaxBytes = 40_000 });
        string? last = null;
        for (int i = 0; i < 4; i++)
        {
            last = await BashTool.ExecuteAsync(sh, Big);
        }

        Assert.Equal(["3.out", "4.out"], Ring(sh));
        Assert.Contains("the first 40000 of 108894 bytes are in /tmp/.output/4.out", last);
        Assert.Equal(40_000, sh.Fs.ReadAllBytes("/tmp/.output/4.out").Length);
        Assert.Equal((await new Shell().RunAsync(Big)).Stdout[..40_000], sh.Fs.ReadAllText("/tmp/.output/4.out"));
    }

    [Fact]
    public async Task CutNeverSplitsACharacterAsync()
    {
        var sh = On(new OutputOverflowOptions { MaxBytes = 40_001 });
        await sh.RunAsync("printf 'é%.0s' $(seq 20000)"); // 40,000 bytes of two-byte characters, 20,000 characters.
        Assert.Empty(Ring(sh));
        var r = await sh.RunAsync("printf 'é%.0s' $(seq 40000)");
        Assert.Equal((40_000, ""), (r.Stdout.Length, r.Stderr));
        var saved = sh.Fs.ReadAllBytes("/tmp/.output/1.out");
        Assert.Equal(40_000, saved.Length);
        Assert.Equal(new string('é', 20_000), Encoding.UTF8.GetString(saved));
    }

    [Fact]
    public async Task RingCountsAgainstTheDiskAndAFullDiskFallsBackAsync()
    {
        var sh = On();
        long before = sh.Fs.UsedBytes;
        await sh.RunAsync(Big);
        Assert.Equal(before + 108_894, sh.Fs.UsedBytes);

        // The ring can't take the agent past its disk limit: the call shows the plain note and nothing fails.
        sh.Fs.Capacity = sh.Fs.UsedBytes + 50_000;
        var r = await sh.RunAsync(Big);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(r.ToToolOutput(), r.ToShownText());
        Assert.False(sh.Fs.Exists("/tmp/.output/2.out"));
        Assert.True(sh.Fs.UsedBytes <= sh.Fs.Capacity);
    }

    [Fact]
    public async Task ACallNeverDropsItsOwnSavedStreamAsync()
    {
        var sh = On(new OutputOverflowOptions { Keep = 1 });
        var text = await BashTool.ExecuteAsync(sh, Big + "; " + BigErr);
        Assert.Contains("all 108894 bytes are in /tmp/.output/1.out", text);
        Assert.EndsWith("\n... [output truncated, 3893 more characters]\n", text); // No room left for stderr in this call.
        Assert.Equal(["1.out"], Ring(sh));
        Assert.Contains("/tmp/.output/2.err", await BashTool.ExecuteAsync(sh, BigErr)); // The next call drops it as usual.
        Assert.Equal(["2.err"], Ring(sh));
    }

    [Fact]
    public void BadOptionsAreRefused()
    {
        Assert.Throws<ArgumentException>(() => On(new OutputOverflowOptions { Keep = 0 }));
        Assert.Throws<ArgumentException>(() => On(new OutputOverflowOptions { MaxBytes = 0 }));
    }

    // ---------- O4: the saved file carries the output's label ----------

    [Fact]
    public async Task SavedFileCarriesTheOutputLabelAsync()
    {
        var net = new Net();
        var sh = On(more: o => new ShellOptions { OutputOverflow = o.OutputOverflow, Labels = new LabelOptions { Mode = LabelMode.Enforce } })
            .AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Methods = ["GET", "POST"], Handler = net });
        await sh.RunAsync("seq 1 20000 > /tmp/secret; seq 1 20000 > /tmp/plain");
        sh.Fs.SetLabel("/tmp/secret", DataLabel.Private);

        await sh.RunAsync("cat /tmp/plain");
        Assert.Equal(default, sh.Fs.GetLabel("/tmp/.output/1.out"));
        await sh.RunAsync("cat /tmp/secret");
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/tmp/.output/2.out"));

        // Reading the saved file is reading the output: it may not leave the machine.
        var r = await sh.RunAsync("curl -sS -d @/tmp/.output/2.out http://api.test/x");
        Assert.Equal(0, net.Sent);
        Assert.Contains("api.test accepts only public data", r.Stderr);
    }

    // ---------- O5: outside snapshots, saves, recordings and forks; restore empties it ----------

    [Fact]
    public async Task SnapshotsSavesForksAndRecordingsLeaveTheRingOutAsync()
    {
        var sh = On();
        using var rec = sh.StartRecording();
        await sh.RunAsync(Big + "; echo work > /tmp/work");
        Assert.Equal(["1.out"], Ring(sh));
        rec.Stop();

        Assert.Contains("/tmp/work", rec.Recording.Calls[0].Files!);
        Assert.DoesNotContain(rec.Recording.Calls[0].Files!, p => p.StartsWith("/tmp/.output", StringComparison.Ordinal));
        Assert.False(rec.Recording.Calls[0].SnapshotAfter!.Fs.Exists(Shell.OverflowDir));

        var snap = sh.Snapshot();
        Assert.False(snap.Fs.Exists(Shell.OverflowDir));
        Assert.True(snap.Fs.IsFile("/tmp/work"));
        Assert.False(sh.Fork().Fs.Exists(Shell.OverflowDir));

        using var saved = new MemoryStream();
        sh.Save(saved);
        saved.Position = 0;
        Assert.False(Shell.Load(saved).Fs.Exists(Shell.OverflowDir));
        Assert.Equal(["1.out"], Ring(sh)); // Taking them leaves this machine's ring alone.

        sh.Restore(snap);
        Assert.False(sh.Fs.Exists(Shell.OverflowDir));
        await sh.RunAsync(Big);
        Assert.Equal(["2.out"], Ring(sh));
    }

    [Fact]
    public async Task RestoreEmptiesTheRingEvenFromASnapshotThatHasOneAsync()
    {
        var off = new Shell();
        await off.RunAsync("mkdir /tmp/.output && echo old > /tmp/.output/1.out");
        var sh = On(new OutputOverflowOptions { Keep = 1 });
        sh.Restore(off.Snapshot());
        Assert.False(sh.Fs.Exists(Shell.OverflowDir));
    }

    // ---------- O6: the audit hashes what the model was shown ----------

    [Fact]
    public async Task AuditHashesTheTextWithTheNoteAsync()
    {
        var log = new List<string>();
        var sh = On(more: o => new ShellOptions { OutputOverflow = o.OutputOverflow, Audit = new AuditOptions { Sink = log.Add } });
        var text = await BashTool.ExecuteAsync(sh, Big);
        Assert.Contains("/tmp/.output/1.out", text);
        var record = JsonNode.Parse(log.Single())!;
        Assert.Equal(Sha(text), record["tool_output_sha256"]!.GetValue<string>());
        Assert.Equal(108_894, record["stdout_bytes"]!.GetValue<int>());
    }

    // ---------- hostile ----------

    [Fact]
    public async Task ALinkOrFileAtTheRingPathIsNotFollowedAsync()
    {
        var sh = On();
        await sh.RunAsync("echo mine > ~/notes; ln -s ~ /tmp/.output");
        var r = await sh.RunAsync(Big);
        Assert.Equal(r.ToToolOutput(), r.ToShownText());
        Assert.False(sh.Fs.Exists("/home/agent/1.out"));
        Assert.Equal("mine\n", sh.Snapshot().Fs.ReadAllText("/home/agent/notes")); // Leaving the link out keeps its target.

        var other = On();
        await other.RunAsync("echo x > /tmp/.output");
        var r2 = await other.RunAsync(Big);
        Assert.Equal(r2.ToToolOutput(), r2.ToShownText());
        Assert.Equal("x\n", other.Fs.ReadAllText("/tmp/.output"));
    }

    [Fact]
    public async Task ARootAgentCantLinkTmpIntoAMountAsync()
    {
        var sh = On(more: o => new ShellOptions { OutputOverflow = o.OutputOverflow, User = "root" });
        await sh.MountAsync("/mnt/m", new MemorySource(id: "m"), MountMode.Live);
        await sh.RunAsync("rm -rf /tmp && ln -s /mnt/m /tmp");
        var r = await sh.RunAsync(Big);
        Assert.Equal(r.ToToolOutput(), r.ToShownText());
        Assert.Equal("", (await sh.RunAsync("ls -A /mnt/m")).Stdout);
    }

    [Fact]
    public async Task AForkNeverReusesTheParentsNamesAsync()
    {
        var sh = On();
        await sh.RunAsync(Big);
        var fork = sh.Fork();
        Assert.Contains("/tmp/.output/2.out", await BashTool.ExecuteAsync(fork, Big));
    }

    [Fact]
    public async Task TheAgentsOwnFilesAreNotOverwrittenAsync()
    {
        var sh = On(new OutputOverflowOptions { Keep = 1 });
        await sh.RunAsync("mkdir /tmp/.output && echo mine > /tmp/.output/1.out");
        var text = await BashTool.ExecuteAsync(sh, Big);
        Assert.Contains("/tmp/.output/2.out", text);
        await sh.RunAsync(Big);
        Assert.Equal("mine\n", sh.Fs.ReadAllText("/tmp/.output/1.out")); // Only the ring's own files are dropped.
        Assert.Equal(["1.out", "3.out"], Ring(sh));
    }

    [Fact]
    public async Task AMountAtTheRingPathGetsNothingAsync()
    {
        var sh = On();
        var source = new MemorySource(id: "m");
        await sh.MountAsync(Shell.OverflowDir, source, MountMode.Live);
        var r = await sh.RunAsync(Big);
        Assert.Equal(r.ToToolOutput(), r.ToShownText());
        Assert.Equal("", (await sh.RunAsync("ls /tmp/.output")).Stdout);
    }

    [Fact]
    public async Task ACallInsideACallSavesNothingAsync()
    {
        var sh = On();
        string? inner = null;
        sh.Register("inner", async c =>
        {
            inner = (await c.Shell.RunAsync(Big)).ToShownText();
            return 0;
        });
        await sh.RunAsync("inner");
        Assert.DoesNotContain("/tmp/.output", inner);
        Assert.Empty(Ring(sh));
    }
}

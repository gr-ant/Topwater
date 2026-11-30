// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Connectors;

namespace Topwater.Tests;

/// <summary>
/// Tests per-file labels from a mount source (<see cref="ILabeledSource"/>, TW015) and the Graph mount's Microsoft Purview
/// sensitivity labels, on the response shapes Microsoft Learn documents for <c>extractSensitivityLabels</c>.
/// </summary>
public class SensitivityLabelTests
{
    private const string Confidential = "5feba255-812e-446a-ac59-a7044ef827b5";
    private const string General = "fa781fdf-68c8-43ec-ae08-c4813deb2144";
    private const string Unmapped = "3937098d-df0c-4c8d-8f66-5876b57b75ba";
    private static readonly DataLabel s_public = default;

    /// <summary>
    /// Records every request that reaches the web.
    /// </summary>
    private sealed class Net : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Sent.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok\n") });
        }
    }

    /// <summary>
    /// A memory source whose files carry labels of their own, recording the order of label and content requests.
    /// </summary>
    private sealed class Labeled(Dictionary<string, object?> files, Func<string, DataLabel> label, string id = "docs") : ILabeledSource
    {
        private readonly MemorySource _inner = new(files, id: id);
        public List<string> Calls { get; } = [];

        public string Type => this._inner.Type;
        public string Id => this._inner.Id;
        public MountCapabilities Capabilities => this._inner.Capabilities;
        public Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken) => this._inner.ListAsync(path, maxEntries, cancellationToken);
        public Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken) => this._inner.StatAsync(path, cancellationToken);

        public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken)
        {
            lock (this.Calls)
            {
                this.Calls.Add("read " + path);
            }

            return this._inner.ReadAsync(path, maxBytes, cancellationToken);
        }

        public Task<string> WriteAsync(string path, byte[] data, string? expectedVersion, CancellationToken cancellationToken) => this._inner.WriteAsync(path, data, expectedVersion, cancellationToken);
        public Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => this._inner.DeleteAsync(path, expectedVersion, cancellationToken);
        public Task<string?> RenameAsync(string path, string to, string? expectedVersion, CancellationToken cancellationToken) => this._inner.RenameAsync(path, to, expectedVersion, cancellationToken);
        public Task<string?> MkdirAsync(string path, CancellationToken cancellationToken) => this._inner.MkdirAsync(path, cancellationToken);

        public Task<DataLabel> LabelAsync(string path, MountEntry entry, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            lock (this.Calls)
            {
                this.Calls.Add("label " + path);
            }

            return Task.FromResult(label(path));
        }
    }

    private static Dictionary<string, object?> Files() => new() { ["secret.txt"] = "the plan\n", ["plain.txt"] = "lunch at noon\n" };

    private static DataLabel SecretIsPrivate(string path) => path == "/secret.txt" ? DataLabel.Private : s_public;

    private static (Shell Shell, Net Net) Make(LabelMode mode = LabelMode.Enforce, DataLabel? defaultLabel = null, List<Exception>? hostErrors = null)
    {
        var net = new Net();
        var labels = defaultLabel is { } d ? new LabelOptions { Mode = mode, DefaultLabel = d } : new LabelOptions { Mode = mode };
        var sh = new Shell(new ShellOptions { Labels = labels, OnHostError = hostErrors is null ? null : hostErrors.Add, StartTime = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero), RandomSeed = 1 })
            .AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Methods = ["GET", "POST"], Handler = net });
        return (sh, net);
    }

    // ---------- per-file labels in the mount framework ----------

    [Fact]
    public async Task SourceLabelsOneFileAndNotItsSiblingAsync()
    {
        var (sh, net) = Make();
        var src = new Labeled(Files(), SecretIsPrivate);
        await sh.MountAsync("/mnt/d", src, new MountOptions());

        // Plain first: once the model is shown a blocked call, the session is private.
        var sent = await sh.RunAsync("cat /mnt/d/plain.txt | curl -sS --data-binary @- http://api.test/x");
        Assert.Equal(0, sent.ExitCode);
        var blocked = await sh.RunAsync("cat /mnt/d/secret.txt | curl -sS --data-binary @- http://api.test/x");
        Assert.Contains("data from /mnt/d/secret.txt is private", blocked.Stderr);
        Assert.Single(net.Sent);
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/mnt/d/secret.txt"));
        Assert.Equal(s_public, sh.Fs.GetLabel("/mnt/d/plain.txt"));

        // The source was asked about the bytes it had just given.
        Assert.True(src.Calls.IndexOf("read /secret.txt") < src.Calls.IndexOf("label /secret.txt"));
    }

    [Fact]
    public async Task SourceLabelOnlyRaisesTheMountsAsync()
    {
        var (sh, _) = Make();
        await sh.MountAsync("/mnt/d", new Labeled(Files(), _ => DataLabel.Untrusted), new MountOptions { Label = DataLabel.Private });
        await sh.RunAsync("cat /mnt/d/plain.txt > /dev/null");
        Assert.Equal(new DataLabel(Integrity.Untrusted, Confidentiality.Private), sh.Fs.GetLabel("/mnt/d/plain.txt"));
    }

    [Fact]
    public async Task CopiesSnapshotsAndForksKeepTheFilesLabelAsync()
    {
        var (sh, _) = Make();
        var src = new Labeled(Files(), SecretIsPrivate);
        await sh.MountAsync("/mnt/d", src, new MountOptions());
        await sh.RunAsync("cp /mnt/d/secret.txt /tmp/copy");
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/tmp/copy"));

        var fork = sh.Fork();
        Assert.Equal(DataLabel.Private, fork.Fs.GetLabel("/tmp/copy"));
        await fork.RunAsync("cat /mnt/d/secret.txt > /dev/null"); // The fork fetches the file again, and asks again.
        Assert.Equal(DataLabel.Private, fork.Fs.GetLabel("/mnt/d/secret.txt"));

        using var saved = new MemoryStream();
        sh.Save(saved);
        var (restored, _) = Make();
        await restored.MountAsync("/mnt/d", new Labeled(Files(), SecretIsPrivate), new MountOptions());
        saved.Position = 0;
        restored.Restore(ShellSnapshot.Load(saved, restored.Options));
        Assert.Equal(DataLabel.Private, restored.Fs.GetLabel("/tmp/copy"));
        await restored.RunAsync("cat /mnt/d/secret.txt > /dev/null");
        Assert.Equal(DataLabel.Private, restored.Fs.GetLabel("/mnt/d/secret.txt"));
    }

    [Fact]
    public async Task StagedEditOfALabelledFileKeepsItsLabelAsync()
    {
        // A mount that accepts only public data refuses the edit; one that accepts private keeps the edit private, also
        // when the agent's changes are made again on a fresh listing.
        var (sh, _) = Make();
        await sh.MountAsync("/mnt/pub", new Labeled(Files(), SecretIsPrivate, "pub"), new MountOptions { Mode = MountMode.Staged });
        var r = await sh.RunAsync("sed -i 's/plan/PLAN/' /mnt/pub/secret.txt");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("blocked", r.Stderr);

        await sh.MountAsync("/mnt/d", new Labeled(Files(), SecretIsPrivate), new MountOptions { Mode = MountMode.Staged, Accepts = DataLabel.Private });
        Assert.Equal(0, (await sh.RunAsync("sed -i 's/plan/PLAN/' /mnt/d/secret.txt")).ExitCode);
        await sh.RefreshMountAsync("/mnt/d");
        Assert.Equal("the PLAN\n", sh.Fs.ReadAllText("/mnt/d/secret.txt"));
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/mnt/d/secret.txt"));
    }

    [Fact]
    public async Task ALabelThatCantBeKnownIsTheDefaultLabelAsync()
    {
        var errors = new List<Exception>();
        var odd = new DataLabel(Integrity.Untrusted, Confidentiality.Private);
        var (sh, net) = Make(defaultLabel: odd, hostErrors: errors);
        await sh.MountAsync("/mnt/d", new Labeled(Files(), _ => throw new InvalidOperationException("label service down")), new MountOptions());
        var r = await sh.RunAsync("cat /mnt/d/plain.txt");
        Assert.Equal("lunch at noon\n", r.Stdout); // The file is readable, only private.
        Assert.Equal(odd, sh.Fs.GetLabel("/mnt/d/plain.txt"));
        Assert.Contains(errors, e => e.Message == "label service down");
        Assert.DoesNotContain("label service down", r.Stderr);
        await sh.RunAsync("curl -s -d x http://api.test/x");
        Assert.Empty(net.Sent); // The session saw private data.
    }

    [Fact]
    public async Task LabelsOffNeverAskAndAPlainMountIsUnchangedAsync()
    {
        var off = new Labeled(Files(), SecretIsPrivate);
        var sh = new Shell();
        await sh.MountAsync("/mnt/d", off, MountMode.ReadOnly);
        await sh.RunAsync("cat /mnt/d/secret.txt /mnt/d/plain.txt");
        Assert.DoesNotContain(off.Calls, c => c.StartsWith("label", StringComparison.Ordinal));

        // With labels on, a source that labels nothing gives the same machine, byte for byte, as a plain source.
        async Task<byte[]> SnapshotAsync(IMountSource source)
        {
            var (s, _) = Make();
            await s.MountAsync("/mnt/d", source, new MountOptions());
            await s.RunAsync("cat /mnt/d/secret.txt > /tmp/a; ls -l /mnt/d");
            using var ms = new MemoryStream();
            s.Save(ms);
            return ms.ToArray();
        }

        // Compare what the save holds, not the zip bytes: each entry's zip timestamp is the host's clock.
        static List<(string, byte[])> Entries(byte[] zip)
        {
            using var archive = new ZipArchive(new MemoryStream(zip));
            return [.. archive.Entries.Select(e => { using var s = e.Open(); using var m = new MemoryStream(); s.CopyTo(m); return (e.FullName, m.ToArray()); })];
        }

        var plain = Entries(await SnapshotAsync(new MemorySource(Files(), id: "docs")));
        var labeled = Entries(await SnapshotAsync(new Labeled(Files(), _ => s_public)));
        Assert.Equal(plain.Select(e => e.Item1), labeled.Select(e => e.Item1));
        Assert.All(plain.Zip(labeled), p => Assert.Equal(p.First.Item2, p.Second.Item2));
    }

    // ---------- Microsoft Purview sensitivity labels through Graph ----------

    /// <summary>
    /// Answers <c>extractSensitivityLabels</c> in front of the fake Graph and passes everything else to it.
    /// </summary>
    private sealed class LabelGraph(GraphFake fake) : DelegatingHandler(fake)
    {
        public Func<string, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } = (_, _) => Task.FromResult(Json(200, Labels(Confidential)));
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (!path.EndsWith("/extractSensitivityLabels", StringComparison.Ordinal))
            {
                return base.SendAsync(request, cancellationToken);
            }

            Assert.Equal("POST", request.Method.Method);
            Assert.Equal("Bearer secret-token", request.Headers.Authorization?.ToString());
            lock (this.Asked)
            {
                this.Asked.Add(path);
            }

            return this.Answer(path, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(int status, string body) => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>
    /// The 200 answer as Microsoft Learn's v1.0 example shows it, with the given label ids.
    /// </summary>
    private static string Labels(params string[] ids) =>
        "{\"value\":{\"@odata.type\":\"microsoft.graph.extractSensitivityLabelsResult\",\"labels\":["
        + string.Join(",", ids.Select(id => $"{{\"sensitivityLabelId\":\"{id}\",\"assignmentMethod\":\"standard\",\"tenantId\":\"fed495cb-8c27-41ea-8749-00b0a084bc3d\"}}"))
        + "]}}";

    private static readonly Dictionary<string, DataLabel> s_map = new() { [Confidential] = DataLabel.Private, [General] = s_public };

    private static async Task<(Shell Shell, Net Net, GraphFake Fake, LabelGraph Graph, GraphSource Source, List<Exception> Errors)> MakeGraphAsync(
        IReadOnlyDictionary<string, DataLabel>? map = null, bool noMap = false)
    {
        var fake = new GraphFake();
        var site = fake.AddSite("Team");
        var drive = fake.AddDrive(site, "Documents");
        fake.Add(drive, "/Budget.xlsx", "budget bytes");
        fake.Add(drive, "/Memo.DOCX", "memo bytes");
        fake.Add(drive, "/notes.txt", "notes");
        var graph = new LabelGraph(fake);
        var src = new GraphSource(_ => ValueTask.FromResult("secret-token"),
            new GraphOptions { Site = fake.SiteUrl, Transport = graph, SensitivityLabels = noMap ? null : map ?? s_map });
        var errors = new List<Exception>();
        var (sh, net) = Make(hostErrors: errors);
        await sh.MountAsync("/mnt/sp", src, new MountOptions());
        return (sh, net, fake, graph, src, errors);
    }

    [Fact]
    public async Task ConfidentialFileCantReachAPublicEndpointAsync()
    {
        var (sh, net, _, graph, _, _) = await MakeGraphAsync();
        graph.Answer = (path, _) => Task.FromResult(Json(200, path.Contains("Budget") ? Labels(Confidential) : Labels()));

        // An unlabelled Office file stays public, and a text file is never looked up.
        Assert.Equal(0, (await sh.RunAsync("cat /mnt/sp/Documents/Memo.DOCX | curl -sS --data-binary @- http://api.test/x")).ExitCode);
        Assert.Equal(0, (await sh.RunAsync("cat /mnt/sp/Documents/notes.txt | curl -sS --data-binary @- http://api.test/x")).ExitCode);
        Assert.Equal(2, net.Sent.Count);

        var r = await sh.RunAsync("cat /mnt/sp/Documents/Budget.xlsx | curl -sS --data-binary @- http://api.test/x");
        Assert.Contains("data from /mnt/sp/Documents/Budget.xlsx is private", r.Stderr);
        Assert.Equal(2, net.Sent.Count);
        Assert.Equal(["root:/Budget.xlsx:/extractSensitivityLabels", "root:/Memo.DOCX:/extractSensitivityLabels"],
            graph.Asked.Select(p => p[(p.IndexOf("root:", StringComparison.Ordinal))..]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task LookupIsCachedPerContentAsync()
    {
        var (sh, _, fake, graph, _, _) = await MakeGraphAsync();
        await sh.RunAsync("cat /mnt/sp/Documents/Budget.xlsx > /dev/null");
        await sh.RefreshMountAsync("/mnt/sp");
        await sh.RunAsync("cat /mnt/sp/Documents/Budget.xlsx > /dev/null");
        Assert.Single(graph.Asked);

        fake.Edit(fake.DriveNamed("Documents"), "/Budget.xlsx", "new budget bytes");
        await sh.RefreshMountAsync("/mnt/sp");
        await sh.RunAsync("cat /mnt/sp/Documents/Budget.xlsx > /dev/null");
        Assert.Equal(2, graph.Asked.Count);
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/mnt/sp/Documents/Budget.xlsx"));
    }

    [Fact]
    public async Task ARenamedDocumentIsStillLookedUpAsync()
    {
        // A Confidential .docx renamed to .txt keeps its label inside it, so the content decides, not the name.
        var (sh, net, fake, graph, _, _) = await MakeGraphAsync();
        fake.Add(fake.DriveNamed("Documents"), "/Secret.txt", "PK\u0003\u0004\u0014\u0000\u0006\u0000[Content_Types].xml the plan");
        await sh.RefreshMountAsync("/mnt/sp");
        var r = await sh.RunAsync("cat /mnt/sp/Documents/Secret.txt | curl -sS --data-binary @- http://api.test/x");
        Assert.Contains("is private", r.Stderr);
        Assert.Empty(net.Sent);
        Assert.Single(graph.Asked);
    }

    [Theory]
    [InlineData("%PDF-1.7", true)]
    [InlineData("PK\u0003\u0004....[Content_Types].xml", true)]
    [InlineData("PK\u0003\u0004 a plain zip", false)]
    [InlineData("plain text", false)]
    [InlineData("", false)]
    public void ContentSniffingFindsOfficeAndPdf(string content, bool labelled) =>
        Assert.Equal(labelled, GraphSource.LooksLabelled(Encoding.Latin1.GetBytes(content)));

    [Fact]
    public void ContentSniffingFindsOleFiles() =>
        Assert.True(GraphSource.LooksLabelled(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0 }));

    [Fact]
    public async Task NoMapMeansNoLookupAsync()
    {
        var (sh, _, _, graph, _, _) = await MakeGraphAsync(noMap: true);
        await sh.RunAsync("cat /mnt/sp/Documents/Budget.xlsx > /dev/null");
        Assert.Empty(graph.Asked);
        Assert.Equal(s_public, sh.Fs.GetLabel("/mnt/sp/Documents/Budget.xlsx"));
    }

    public static TheoryData<int, string> FailClosedAnswers => new()
    {
        // 423 as Learn documents it, with one of its error codes.
        { 423, "{\"error\":{\"code\":\"fileDoubleKeyEncrypted\",\"message\":\"The file is locked.\"}}" },
        { 403, "{\"error\":{\"code\":\"accessDenied\",\"message\":\"no\"}}" },
        { 200, Labels(Unmapped) },
        { 200, Labels(General, Unmapped) },
        { 200, "not json" },
        { 200, "[]" },
        { 200, "{\"value\":{\"labels\":{}}}" },
        { 200, "{\"value\":{}}" },
        { 200, "{\"value\":{\"labels\":[{\"sensitivityLabelId\":\"<script>\"}]}}" },
        { 200, "{\"value\":{\"labels\":[{\"sensitivityLabelId\":42}]}}" },
        { 200, "{\"value\":{\"labels\":[\"" + Confidential + "\"]}}" },
        { 200, "{\"value\":{\"labels\":[{\"sensitivityLabelId\":\"" + new string('a', 100_000) + "\"}]}}" },
        { 200, "{\"value\":{\"labels\":[" + string.Join(",", Enumerable.Repeat($"{{\"sensitivityLabelId\":\"{General}\"}}", 5000)) + "]}}" },
        { 200, new string('[', 10_000) + new string(']', 10_000) },
    };

    [Theory]
    [MemberData(nameof(FailClosedAnswers))]
    public async Task AnyAnswerButAMappedLabelIsPrivateAsync(int status, string body)
    {
        var (sh, net, _, graph, _, errors) = await MakeGraphAsync();
        graph.Answer = (_, _) => Task.FromResult(Json(status, body));
        var r = await sh.RunAsync("cat /mnt/sp/Documents/Memo.DOCX | curl -sS --data-binary @- http://api.test/x");
        Assert.Contains("is private", r.Stderr);
        Assert.Empty(net.Sent);
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/mnt/sp/Documents/Memo.DOCX"));
        var error = Assert.Single(errors);
        Assert.True(error.Message.Length < 200, error.Message); // Bounded, and no id from Graph but a parsed GUID.
        Assert.DoesNotContain("<script>", error.Message);
        Assert.DoesNotContain("aaaa", error.Message);
    }

    [Fact]
    public async Task UnmappedLabelIsNamedToTheHostOnlyAsync()
    {
        var (sh, _, _, graph, _, errors) = await MakeGraphAsync();
        graph.Answer = (_, _) => Task.FromResult(Json(200, Labels(Unmapped.ToUpperInvariant())));
        var r = await sh.RunAsync("cat /mnt/sp/Documents/Memo.DOCX");
        Assert.Equal("memo bytes", r.Stdout);
        Assert.DoesNotContain(Unmapped, r.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Unmapped, Assert.Single(errors).Message);
    }

    [Fact]
    public async Task MapKeysAreGuidsInAnyCaseAsync()
    {
        var (sh, _, _, _, _, _) = await MakeGraphAsync(new Dictionary<string, DataLabel> { [Confidential.ToUpperInvariant()] = DataLabel.Untrusted });
        await sh.RunAsync("cat /mnt/sp/Documents/Budget.xlsx > /dev/null");
        Assert.Equal(DataLabel.Untrusted, sh.Fs.GetLabel("/mnt/sp/Documents/Budget.xlsx"));

        Assert.Throws<ArgumentException>(() => new GraphSource(_ => ValueTask.FromResult(""),
            new GraphOptions { Drive = "me", SensitivityLabels = new Dictionary<string, DataLabel> { ["Confidential"] = DataLabel.Private } }));
    }

    [Fact]
    public async Task SlowLookupIsPrivateWithinItsTimeLimitAsync()
    {
        var (sh, net, _, graph, src, errors) = await MakeGraphAsync();
        src.LabelTimeout = TimeSpan.FromMilliseconds(200);
        graph.Answer = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, Labels());
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = await sh.RunAsync("cat /mnt/sp/Documents/Memo.DOCX | curl -sS --data-binary @- http://api.test/x");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), clock.Elapsed.ToString());
        Assert.Contains("is private", r.Stderr);
        Assert.Empty(net.Sent);
        Assert.Single(errors);
    }

    [Fact]
    public async Task HugeAnswerIsCutAndPrivateAsync()
    {
        var (sh, _, _, graph, _, _) = await MakeGraphAsync();
        graph.Answer = (_, _) => Task.FromResult(Json(200, Labels(General) + new string(' ', GraphSource.MaxLabelResponse * 4)));
        await sh.RunAsync("cat /mnt/sp/Documents/Memo.DOCX > /dev/null");
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/mnt/sp/Documents/Memo.DOCX"));
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Represents a recorded session: the options and the starting machine, then every tool call with what it returned.
/// </summary>
/// <remarks>
/// Replay a recording against a fresh shell, another starting machine, another Topwater version or a real Linux box to see
/// what changed. See docs/snapshots-and-recordings.md for the file format.
/// </remarks>
public sealed class Recording
{
    /// <summary>
    /// The version of history.jsonl that this Topwater writes. <see cref="Load(Stream, Func{string, Stream}?, ShellOptions?)"/>
    /// refuses newer versions.
    /// </summary>
    public const int FormatVersion = 1;
    private const string HistoryFormat = "topwater-history";
    private const string LegacyFormat = "topwater-recording"; // The JSON Lines recordings that came before .topwater files.

    /// <summary>
    /// Initializes a new instance of the <see cref="Recording"/> class: an empty recording of a machine and the options it runs with.
    /// </summary>
    /// <param name="start">The machine before the first call.</param>
    /// <param name="options">The options the recorded shell runs with.</param>
    public Recording(ShellSnapshot start, ShellOptions options)
    {
        this.Start = start;
        this.User = options.User; this.Hostname = options.Hostname; this.StartTime = options.StartTime; this.RandomSeed = options.RandomSeed;
        this.MaxLoopIterations = options.MaxLoopIterations; this.MaxExtractBytes = options.MaxExtractBytes; this.MaxExtractEntries = options.MaxExtractEntries;
        this.MaxCallDuration = options.MaxCallDuration; this.MaxFileSystemBytes = options.MaxFileSystemBytes; this.MaxStringBytes = options.MaxStringBytes;
    }

    /// <summary>
    /// Gets or sets when the recording started.
    /// </summary>
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>
    /// Gets or sets the Topwater version that made the recording. It is for information only.
    /// </summary>
    public string? TopwaterVersion { get; set; } = CurrentVersion;
    /// <summary>
    /// Gets free-form facts about the run, such as the model, task, harness and outcome.
    /// </summary>
    public Dictionary<string, string> Metadata { get; init; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Gets the app's own commands that the shell had (not the built-ins). A replay target needs them registered too.
    /// </summary>
    public List<string> AppCommands { get; init; } = [];
    /// <summary>
    /// Gets or sets the machine before the first call.
    /// </summary>
    public ShellSnapshot Start { get; set; }
    /// <summary>
    /// Gets the tool calls, in order.
    /// </summary>
    public List<RecordedCall> Calls { get; init; } = [];

    // The ShellOptions that shape behaviour (not FileSystem, which the snapshot replaces).
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.User"/>.
    /// </summary>
    public string User { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.Hostname"/>.
    /// </summary>
    public string Hostname { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.StartTime"/>.
    /// </summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.RandomSeed"/>.
    /// </summary>
    public int? RandomSeed { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.MaxLoopIterations"/>.
    /// </summary>
    public int MaxLoopIterations { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.MaxExtractBytes"/>.
    /// </summary>
    public long MaxExtractBytes { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.MaxExtractEntries"/>.
    /// </summary>
    public int MaxExtractEntries { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.MaxCallDuration"/>.
    /// </summary>
    public TimeSpan MaxCallDuration { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.MaxFileSystemBytes"/>.
    /// </summary>
    public long MaxFileSystemBytes { get; set; }
    /// <summary>
    /// Gets or sets the recorded shell's <see cref="ShellOptions.MaxStringBytes"/>.
    /// </summary>
    public long MaxStringBytes { get; set; }
    /// <summary>
    /// Gets or sets the web access that the shell had (<see cref="Shell.AllowWeb(WebPolicy)"/>), without its credentials or
    /// handler, or <see langword="null"/> when it had none.
    /// </summary>
    /// <remarks>
    /// A replay serves the recorded responses under this policy and never touches the network.
    /// </remarks>
    public WebPolicy? Web { get; set; }
    /// <summary>
    /// Gets or sets what the mounts held when recording started, as the answers to the listings and reads that a replay starts with.
    /// </summary>
    public List<MountExchange> MountStart { get; set; } = [];

    /// <summary>
    /// Gets a value indicating whether the recording ran on a virtual clock with a random seed, so that a replay on the same
    /// Topwater must match exactly.
    /// </summary>
    public bool IsDeterministic => this.StartTime != null && this.RandomSeed != null;

    /// <summary>
    /// Creates options for a shell that behaves like the recorded one.
    /// </summary>
    /// <returns>The new options.</returns>
    public ShellOptions CreateOptions() => new()
    {
        User = this.User, Hostname = this.Hostname, StartTime = this.StartTime, RandomSeed = this.RandomSeed, MaxLoopIterations = this.MaxLoopIterations,
        MaxExtractBytes = this.MaxExtractBytes, MaxExtractEntries = this.MaxExtractEntries, MaxCallDuration = this.MaxCallDuration,
        MaxFileSystemBytes = this.MaxFileSystemBytes, MaxStringBytes = this.MaxStringBytes,
    };

    /// <summary>
    /// Creates a fresh shell at the recording's start.
    /// </summary>
    /// <remarks>
    /// The shell gets the recording's options, then <paramref name="configure"/> runs (register your commands there), and then
    /// the start snapshot is restored.
    /// </remarks>
    /// <param name="configure">A callback that sets up the shell before the snapshot is restored, or <see langword="null"/>.</param>
    /// <param name="start">The machine to start from, or <see langword="null"/> for the recording's start.</param>
    /// <returns>The new shell.</returns>
    public Shell CreateShell(Action<Shell>? configure = null, ShellSnapshot? start = null) => this.CreateShell(configure, start, 0);

    /// <summary>
    /// Creates a fresh shell at the recording's start that runs from a given call onwards.
    /// </summary>
    /// <param name="configure">A callback that sets up the shell before the snapshot is restored, or <see langword="null"/>.</param>
    /// <param name="start">The machine to start from, or <see langword="null"/> for the recording's start.</param>
    /// <param name="firstCall">The call that the shell runs first, so that its web requests get that call's recorded responses.</param>
    /// <returns>The new shell.</returns>
    public Shell CreateShell(Action<Shell>? configure, ShellSnapshot? start, int firstCall)
    {
        var shell = new Shell(this.CreateOptions());
        configure?.Invoke(shell);
        // This always comes after configure, which may have allowed the web: a replay serves what was recorded and never goes live.
        var w = this.Web ?? WebSession.NoNetwork;
        shell.AllowWeb(new WebSession(new WebPolicy
        {
            Domains = w.Domains, Methods = w.Methods, ApprovalMethods = w.ApprovalMethods, AllowHttp = w.AllowHttp, MaxResponseBytes = w.MaxResponseBytes, MaxRequestsPerCall = w.MaxRequestsPerCall,
            MaxRequests = w.MaxRequests, Timeout = w.Timeout, MaxRedirects = w.MaxRedirects, ExplainBlocked = w.ExplainBlocked,
            Credentials = w.Credentials.Keys.ToDictionary(h => h, _ => (Func<string>)(() => ""), StringComparer.OrdinalIgnoreCase),
        }, [.. this.Calls.Skip(firstCall).SelectMany(c => c.Web ?? [])]));
        // The recorded answers, never a real source (even if configure mounted one).
        shell.MountTable.ReplayAnswers = [.. this.MountStart, .. this.Calls.Skip(firstCall).SelectMany(c => c.Mounts ?? [])];
        shell.Restore(start ?? this.Start);
        return shell;
    }

    /// <summary>
    /// Rebuilds the machine as it was after call <paramref name="index"/>.
    /// </summary>
    /// <remarks>
    /// The machine is restored from the nearest snapshot at or before the call, and then the calls after that snapshot run again.
    /// The result is exact for a deterministic recording on the same Topwater.
    /// </remarks>
    /// <param name="index">The call's position, or -1 for the machine before the first call.</param>
    /// <param name="configure">A callback that sets up the shell before the snapshot is restored, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A shell holding the machine after that call.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is less than -1 or not less than the number of calls.</exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    public Task<Shell> ShellAtAsync(int index, Action<Shell>? configure = null, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => this.ShellAtCoreAsync(index, configure, cancellationToken));

    private async Task<Shell> ShellAtCoreAsync(int index, Action<Shell>? configure, CancellationToken cancellationToken)
    {
        if (index < -1 || index >= this.Calls.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        int from = index;
        while (from >= 0 && this.Calls[from].SnapshotAfter == null)
        {
            from--;
        }

        var shell = this.CreateShell(configure, from >= 0 ? this.Calls[from].SnapshotAfter : null, from + 1);
        for (int i = from + 1; i <= index; i++)
        {
            await shell.RunAsync(this.Calls[i].Command, cancellationToken).ConfigureAwait(false);
        }

        return shell;
    }

    /// <summary>
    /// Runs every call against <paramref name="target"/> and compares what it returned with the recording.
    /// </summary>
    /// <param name="target">The target to replay against.</param>
    /// <param name="options">The options for the replay, or <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The report of what came back and how it differed.</returns>
    public Task<ReplayReport> ReplayAsync(IReplayTarget target, ReplayOptions? options = null, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => this.ReplayCoreAsync(target, options, cancellationToken));

    private async Task<ReplayReport> ReplayCoreAsync(IReplayTarget target, ReplayOptions? options, CancellationToken cancellationToken)
    {
        options ??= new ReplayOptions();
        var results = new List<ReplayedCall>();
        int differing = 0;
        foreach (var call in this.Calls)
        {
            var actual = await target.RunAsync(call.Command, cancellationToken).ConfigureAwait(false);
            var replayed = new ReplayedCall(call, actual, Compare(call, actual, options));
            results.Add(replayed);
            options.OnCall?.Invoke(replayed);
            if (replayed.Differences.Count > 0 && ++differing >= options.StopAfter)
            {
                break;
            }
        }
        var warnings = new List<string>();
        if (target is ShellTarget { Shell: var shell } && this.AppCommands.Where(c => !shell.Commands.ContainsKey(c)).ToList() is { Count: > 0 } missing)
        {
            warnings.Add($"the recording used app commands the target doesn't have: {string.Join(", ", missing)}");
        }

        return new ReplayReport(target.Name, this.Calls.Count, results, warnings) { Normalize = options.Normalize };
    }

    /// <summary>
    /// Replays on a fresh Topwater shell at the recording's start (see <see cref="CreateShell(Action{Shell}, ShellSnapshot)"/>).
    /// </summary>
    /// <param name="options">The options for the replay, or <see langword="null"/> for the defaults.</param>
    /// <param name="configure">A callback that sets up the shell before the snapshot is restored, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The report of what came back and how it differed.</returns>
    public Task<ReplayReport> ReplayAsync(ReplayOptions? options = null, Action<Shell>? configure = null, CancellationToken cancellationToken = default) =>
        OffContext.Run(async () =>
        {
            var target = new ShellTarget(this.CreateShell(configure));
            await using var targetDisposal = target.ConfigureAwait(false);
            return await this.ReplayCoreAsync(target, options, cancellationToken).ConfigureAwait(false);
        });

    private static List<ReplayDifference> Compare(RecordedCall expected, ShellResult actual, ReplayOptions o)
    {
        var diffs = new List<ReplayDifference>();
        string N(string? s) => o.Normalize is { } f && s != null ? f(s) : s ?? "";
        void Check(ReplayFields field, string name, string? e, string? a)
        {
            if ((o.Fields & field) != 0 && N(e) != N(a))
            {
                diffs.Add(new(expected.Index, expected.Command, name, e ?? "", a ?? ""));
            }
        }
        Check(ReplayFields.ExitCode, "exitCode", expected.ExitCode.ToString(CultureInfo.InvariantCulture), actual.ExitCode.ToString(CultureInfo.InvariantCulture));
        Check(ReplayFields.Stdout, "stdout", expected.Stdout, actual.Stdout);
        Check(ReplayFields.Stderr, "stderr", expected.Stderr, actual.Stderr);
        Check(ReplayFields.Trailer, "trailer", expected.Trailer, actual.Trailer);
        return diffs;
    }

    /// <summary>
    /// Creates a copy whose calls hold what <paramref name="target"/> returns now, for when behaviour changed on purpose.
    /// </summary>
    /// <remarks>
    /// The header, metadata and start are kept. On a <see cref="ShellTarget"/>, a call that had a snapshot (and the last call)
    /// gets a fresh one, and each call gets its time and changed files.
    /// </remarks>
    /// <param name="target">The target to run the calls against.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The new recording.</returns>
    public Task<Recording> RerecordAsync(IReplayTarget target, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => this.RerecordCoreAsync(target, cancellationToken));

    private async Task<Recording> RerecordCoreAsync(IReplayTarget target, CancellationToken cancellationToken)
    {
        var copy = new Recording(this.Start, this.CreateOptions()) { Created = DateTimeOffset.UtcNow, Metadata = new(this.Metadata, StringComparer.Ordinal), AppCommands = [.. this.AppCommands], Web = this.Web, MountStart = this.MountStart };
        var shell = (target as ShellTarget)?.Shell;
        var before = shell?.Snapshot();
        for (int i = 0; i < this.Calls.Count; i++)
        {
            var call = this.Calls[i];
            DateTimeOffset? started = shell?.NowUtc;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var r = await target.RunAsync(call.Command, cancellationToken).ConfigureAwait(false);
            var after = shell?.Snapshot();
            copy.Calls.Add(RecordedCall.From(call.Index, call.Command, r, watch.Elapsed) with
            {
                Time = started,
                Files = after == null ? null : ShellSnapshot.ChangedFiles(before!, after),
                Web = shell?.Web?.TakeLog() is { Count: > 0 } w ? w : null,
                SnapshotAfter = call.SnapshotAfter != null || i == this.Calls.Count - 1 ? after : null,
            });
            before = after;
        }
        return copy;
    }

    // ---------- The file ----------

    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Command output, never embedded in HTML.
        Converters = { new EscapedStringConverter() }, // Escaped bytes as \udcXX, as the other ports write them.
    };

    /// <summary>
    /// Writes the recording as a .topwater file (spec/topwater-file).
    /// </summary>
    /// <remarks>
    /// manifest.json is the machine after the last call, history.jsonl holds the calls, and checkpoints/&lt;n&gt;.json holds the
    /// start (0) and the machine after each call that has a snapshot (n is the number of calls run). All of them share one set
    /// of blobs.
    /// </remarks>
    /// <param name="stream">The stream to write to. It is left open.</param>
    public void Save(Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        var written = new HashSet<string>(StringComparer.Ordinal);
        (this.Calls.LastOrDefault(c => c.SnapshotAfter != null)?.SnapshotAfter ?? this.Start).WriteTo(zip, "manifest.json", written);
        var header = new Header
        {
            Format = HistoryFormat, Version = FormatVersion, Created = Iso(this.Created), Topwater = this.TopwaterVersion,
            Options = new OptionsEntry
            {
                User = this.User, Hostname = this.Hostname, StartTime = this.StartTime is { } st ? Iso(st) : null, RandomSeed = this.RandomSeed,
                MaxLoopIterations = this.MaxLoopIterations, MaxExtractBytes = this.MaxExtractBytes, MaxExtractEntries = this.MaxExtractEntries,
                MaxCallDurationMs = this.MaxCallDuration == Timeout.InfiniteTimeSpan ? -1 : (long)this.MaxCallDuration.TotalMilliseconds,
                MaxFileSystemBytes = this.MaxFileSystemBytes, MaxStringBytes = this.MaxStringBytes,
            },
            AppCommands = this.AppCommands.Count > 0 ? this.AppCommands : null,
            Metadata = this.Metadata.Count > 0 ? this.Metadata : null,
            Web = this.Web is { } p ? new WebEntry
            {
                Domains = [.. p.Domains], Methods = [.. p.Methods], ApprovalMethods = p.ApprovalMethods.Count > 0 ? [.. p.ApprovalMethods] : null, AllowHttp = p.AllowHttp, MaxResponseBytes = p.MaxResponseBytes,
                MaxRequestsPerCall = p.MaxRequestsPerCall, MaxRequests = p.MaxRequests, TimeoutMs = (long)p.Timeout.TotalMilliseconds,
                MaxRedirects = p.MaxRedirects, ExplainBlocked = p.ExplainBlocked, Credentials = [.. p.Credentials.Keys.Order(StringComparer.Ordinal)],
            } : null,
            Mounts = this.MountStart.Count > 0 ? new JsonArray([.. this.MountStart.Select(x => MountExchangeEntry(x, zip, written))]) : null,
        };
        // The response bodies' blobs go first, because a zip writes one entry at a time.
        var lines = this.Calls.Select(c => JsonSerializer.Serialize(new CallEntry
        {
            Index = c.Index, Command = c.Command, Stdout = c.Stdout, Stderr = c.Stderr, ExitCode = c.ExitCode, Trailer = c.Trailer,
            ElapsedMs = Math.Round(c.Elapsed.TotalMilliseconds, 3), Time = c.Time is { } t ? Iso(t) : null,
            Files = c.Files is { Count: > 0 } f ? f : null,
            Web = c.Web is { Count: > 0 } web ? [.. web.Select(x => ExchangeEntry.From(x, zip, written))] : null,
            Mounts = c.Mounts is { Count: > 0 } mounts ? new JsonArray([.. mounts.Select(x => MountExchangeEntry(x, zip, written))]) : null,
        }, s_json)).ToList();
        using (var w = new StreamWriter(zip.CreateEntry("history.jsonl", CompressionLevel.Fastest).Open(), new UTF8Encoding(false)) { NewLine = "\n" })
        {
            w.WriteLine(JsonSerializer.Serialize(header, s_json));
            foreach (var line in lines)
            {
                w.WriteLine(line);
            }
        }
        this.Start.WriteTo(zip, "checkpoints/0.json", written);
        for (int i = 0; i < this.Calls.Count; i++)
        {
            this.Calls[i].SnapshotAfter?.WriteTo(zip, $"checkpoints/{i + 1}.json", written);
        }
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>
    /// Writes the recording to <paramref name="path"/> as a .topwater file (see <see cref="Save(Stream)"/>).
    /// </summary>
    /// <param name="path">The path of the file to write.</param>
    public void Save(string path)
    {
        // Write through a temporary file, so that a failed save never leaves a half-written file where the old one was.
        var temp = path + ".tmp";
        try
        {
            using (var file = File.Create(temp))
            {
                this.Save(file);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>
    /// Reads a .topwater file, or an older JSON Lines recording whose side-car snapshots resolve next to it.
    /// </summary>
    /// <param name="path">The path of the file to read.</param>
    /// <param name="limits">
    /// The limits to load under, or <see langword="null"/> for the defaults. See
    /// <see cref="Load(Stream, Func{string, Stream}?, ShellOptions?)"/>.
    /// </param>
    /// <returns>The recording.</returns>
    /// <exception cref="InvalidDataException">The file is malformed.</exception>
    /// <exception cref="NotSupportedException">The file has a newer format version.</exception>
    public static Recording Load(string path, ShellOptions? limits = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        using var file = File.OpenRead(path);
        return Load(file, rel => File.OpenRead(SafeJoin(dir, rel)), limits);
    }

    private static string SafeJoin(string dir, string rel)
    {
        var full = Path.GetFullPath(Path.Combine(dir, rel));
        return full.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : throw Bad($"snapshot path {rel} leaves the recording's directory");
    }

    /// <summary>
    /// The most snapshots (checkpoints) that one recording may hold, the start included.
    /// </summary>
    public const int MaxSnapshots = 1000;
    /// <summary>
    /// The multiple of the limits' <see cref="ShellOptions.MaxFileSystemBytes"/> that the files of all of a recording's snapshots
    /// may hold together.
    /// </summary>
    public const int MaxSnapshotsFileSystems = 4;

    // An old recording's side-car name: plain segments of safe characters, with nothing a resolver could read as a root, drive,
    // URL, query, escape or parent.
    private static readonly System.Text.RegularExpressions.Regex s_sideCarName = new(@"^(?!\.+(/|\z))[A-Za-z0-9._-]+(/(?!\.+(/|\z))[A-Za-z0-9._-]+)*\z");

    private const string Invalid = "not a valid Topwater recording: ";
    private static InvalidDataException Bad(string why) => new(Invalid + why);

    /// <summary>
    /// Reads a .topwater file written by <see cref="Save(Stream)"/>, or an older JSON Lines recording.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A .topwater file without history, such as a snapshot, gives a recording with no calls.
    /// </para>
    /// <para>
    /// Snapshots are loaded as untrusted (see <see cref="ShellSnapshot.Load(Stream, ShellOptions)"/>) under
    /// <paramref name="limits"/>, or else under the default limits, never under the ones the file names. The replay shell's
    /// limits are the file's, clamped to the same bound, so a recording can lower limits but never raise them.
    /// </para>
    /// </remarks>
    /// <param name="stream">The stream to read.</param>
    /// <param name="openSnapshot">
    /// Opens an older recording's side-car snapshot by the relative name that the recording gives. The name is only ever plain
    /// segments of letters, digits, '.', '_' and '-', and the opener must treat it as nothing else.
    /// </param>
    /// <param name="limits">The limits to load under, or <see langword="null"/> for the defaults.</param>
    /// <returns>The recording.</returns>
    /// <exception cref="InvalidDataException">The file is malformed.</exception>
    /// <exception cref="NotSupportedException">The file has a newer format version.</exception>
    public static Recording Load(Stream stream, Func<string, Stream>? openSnapshot = null, ShellOptions? limits = null)
    {
        limits ??= new ShellOptions();
        long maxFile = MaxSnapshotsFileSystems * ShellSnapshot.MaxArchiveBytes(limits);
        bool zip;
        if (!stream.CanSeek)
        {
            var copy = new MemoryStream();
            int b0 = stream.ReadByte(), b1 = b0 < 0 ? -1 : stream.ReadByte();
            if (b0 >= 0)
            {
                copy.WriteByte((byte)b0);
            }

            if (b1 >= 0)
            {
                copy.WriteByte((byte)b1);
            }

            zip = b0 == 'P' && b1 == 'K';
            long max = zip ? maxFile : MaxJsonLinesBytes(limits);
            try { ShellSnapshot.ReadCapped(stream, copy, max - copy.Length, "the file"); }
            catch (InvalidDataException) { throw Bad(zip ? $"the file is larger than {max} bytes" : JsonLinesTooLarge(max)); }
            copy.Position = 0;
            stream = copy;
        }
        else
        {
            long at = stream.Position;
            zip = stream.ReadByte() == 'P' && stream.ReadByte() == 'K';
            stream.Position = at;
            // An old recording is read line by line into strings, so refuse a large one by its length before reading it.
            if (!zip && stream.Length - at > MaxJsonLinesBytes(limits))
            {
                throw Bad(JsonLinesTooLarge(MaxJsonLinesBytes(limits)));
            }
        }
        return ShellSnapshot.Checked(() => zip ? LoadTopwater(stream, limits, maxFile) : LoadJsonLines(stream, openSnapshot, limits), Invalid);
    }

    private static Recording LoadTopwater(Stream stream, ShellOptions limits, long maxFile)
    {
        long start = stream.Position;
        using var zip = ShellSnapshot.OpenZip(stream, limits, maxFile);
        if (zip.GetEntry("history.jsonl") is not { } history)
        {
            var machine = ShellSnapshot.ReadManifest(zip, "manifest.json", limits);
            return new Recording(machine, new ShellOptions
            {
                User = machine.User, Hostname = machine.Hostname, MaxLoopIterations = limits.MaxLoopIterations, MaxExtractBytes = limits.MaxExtractBytes,
                MaxExtractEntries = limits.MaxExtractEntries, MaxCallDuration = limits.MaxCallDuration, MaxFileSystemBytes = limits.MaxFileSystemBytes,
                MaxStringBytes = limits.MaxStringBytes,
            });
        }
        // Read as it inflates, never whole: deflate shrinks a run of newlines a thousandfold.
        using var reader = new StreamReader(new CappedStream(history.Open(), MaxHistoryBytes(limits)), new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: false);
        var h = ReadHeader(reader, HistoryFormat, FormatVersion);

        // The checkpoints, checked by name before any is read.
        var checkpoints = new SortedDictionary<int, string>();
        foreach (var e in zip.Entries)
        {
            if (!e.FullName.StartsWith("checkpoints/", StringComparison.Ordinal))
            {
                continue;
            }

            if (s_checkpointName.Match(e.FullName) is not { Success: true } m)
            {
                throw Bad($"unexpected entry {JsonSerializer.Serialize(e.FullName)}");
            }

            if (checkpoints.Count >= MaxSnapshots)
            {
                throw Bad($"more than {MaxSnapshots} checkpoints");
            }

            if (!checkpoints.TryAdd(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), e.FullName))
            {
                throw Bad($"{e.FullName} appears twice");
            }
        }
        if (!checkpoints.ContainsKey(0))
        {
            throw Bad("checkpoints/0.json (the start) is missing");
        }

        var budget = new SnapshotBudget(limits);
        // Every manifest is inflated and read on load, so all of them together are capped too, at 4 x what one may hold.
        long manifestBytes = 0, maxManifests = MaxSnapshotsFileSystems * ShellSnapshot.MaxManifestBytes(limits);
        byte[] Charge(byte[] bytes) => (manifestBytes += bytes.Length) <= maxManifests ? bytes
            : throw Bad($"the manifests of the checkpoints hold more than {maxManifests} bytes together ({MaxSnapshotsFileSystems} x the most one manifest may hold)");
        var rec = NewRecording(h, budget.Add(ShellSnapshot.ReadManifest(zip, checkpoints[0], limits, budget.Files, Charge)), limits);
        long webBytes = 0;
        Func<string?, long, string, byte[]> readBlob = (blob, size, where) =>
        {
            // All the response bodies together must fit within one machine's worth of files.
            if ((webBytes += size) > limits.MaxFileSystemBytes)
            {
                throw Bad($"{where}: the recorded responses hold more than {limits.MaxFileSystemBytes} bytes (MaxFileSystemBytes)");
            }

            if (size == 0)
            {
                return [];
            }

            if (!ShellSnapshot.Blob.IsMatch(blob ?? ""))
            {
                throw Bad($"{where}: bad blob {JsonSerializer.Serialize(blob)}");
            }

            var entry = zip.GetEntry("blobs/" + blob) ?? throw Bad($"{where}: blob {blob} is missing");
            var raw = new MemoryStream();
            using (var st = entry.Open())
            {
                ShellSnapshot.ReadCapped(st, raw, size, "blob " + blob);
            }

            var b = raw.ToArray();
            if (b.Length != size || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant() != blob)
            {
                throw Bad($"{where}: blob {blob} doesn't hold the {size} bytes it should");
            }

            return b;
        };
        ReadCalls(reader, rec, (_, _) => null, limits, readBlob);
        rec.MountStart = MountExchanges(h.Mounts, "header mounts", readBlob);

        // The file's machine is the one after the last checkpoint, and a reader of either must see the same machine.
        var (lastN, lastName) = checkpoints.Last();
        if (lastN > rec.Calls.Count)
        {
            throw Bad($"{lastName} is past the last call ({rec.Calls.Count})");
        }

        var last = Charge(ShellSnapshot.ReadManifestBytes(zip, lastName, limits));
        if (!SameJson(ShellSnapshot.ReadManifestBytes(zip, "manifest.json", limits), last))
        {
            throw Bad($"manifest.json is not the machine of {lastName}, the last checkpoint");
        }

        // The other checkpoints are checked against the limits now and built when a replay needs one. For that, the file stays in
        // memory, compressed, instead of every machine in it being built.
        if (checkpoints.Count == 1)
        {
            return rec;
        }

        stream.Position = start;
        var file = new MemoryStream();
        stream.CopyTo(file);
        var kept = new ShellSnapshot.Kept(4);
        ZipArchive? reread = null;
        foreach (var (n, name) in checkpoints.Skip(1))
        {
            var snap = ShellSnapshot.ReadOutline(n == lastN ? last : Charge(ShellSnapshot.ReadManifestBytes(zip, name, limits, check: false)), name, limits, budget.Files, budget.Bytes, () => ShellSnapshot.Checked(() =>
            {
                reread ??= new ZipArchive(new MemoryStream(file.GetBuffer(), 0, (int)file.Length, writable: false), ZipArchiveMode.Read);
                return ShellSnapshot.ReadManifest(reread, name, limits);
            }, Invalid), kept);
            budget.Count();
            rec.Calls[n - 1] = rec.Calls[n - 1] with { SnapshotAfter = snap };
        }
        return rec;
    }

    // Compares as the readers see them: key order and spacing aside, and without a node per value of what they skip (a padded array).
    private static bool SameJson(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b) || ShellSnapshot.CanonicalManifest(a).AsSpan().SequenceEqual(ShellSnapshot.CanonicalManifest(b));

    /// <summary>
    /// Gets the most bytes that history.jsonl may inflate to: twice what the session's variables may hold.
    /// </summary>
    internal static long MaxHistoryBytes(ShellOptions o) => 2 * o.MaxStringBytes;

    /// <summary>
    /// Reads at most a set number of bytes from a stream, and fails past that, whatever the source claims.
    /// </summary>
    private sealed class CappedStream(Stream inner, long max) : Stream
    {
        private long _read;
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, (int)Math.Min(count, max + 1 - this._read));
            if ((this._read += n) > max)
            {
                throw Bad($"history.jsonl is larger than {max} bytes (2 x MaxStringBytes)");
            }

            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => this._read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { inner.Dispose(); } base.Dispose(disposing); }
    }

    /// <summary>
    /// Gets the size of the largest old JSON Lines recording that loads: MaxFileSystemBytes. Its side-car snapshots are capped on
    /// their own.
    /// </summary>
    internal static long MaxJsonLinesBytes(ShellOptions o) => o.MaxFileSystemBytes;
    private static string JsonLinesTooLarge(long max) => $"a JSON Lines recording larger than {max} bytes (MaxFileSystemBytes)";

    private static readonly System.Text.RegularExpressions.Regex s_checkpointName = new(@"^checkpoints/(0|[1-9][0-9]{0,8})\.json\z");

    private static Recording LoadJsonLines(Stream stream, Func<string, Stream>? openSnapshot, ShellOptions limits)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var h = ReadHeader(reader, LegacyFormat, 1);
        var budget = new SnapshotBudget(limits);
        ShellSnapshot Snap(SnapshotRef? r, string what)
        {
            if (r?.Embedded is { } b64)
            {
                byte[] bytes;
                try { bytes = Convert.FromBase64String(b64); }
                catch (FormatException) { throw Bad($"{what}: the embedded snapshot is not base64"); }
                return budget.Add(ShellSnapshot.Load(new MemoryStream(bytes), limits, budget.Files));
            }
            if (r?.File is { } rel)
            {
                if (!s_sideCarName.IsMatch(rel))
                {
                    throw Bad($"snapshot path {JsonSerializer.Serialize(rel)} is not a plain relative name");
                }

                if (openSnapshot == null)
                {
                    throw Bad($"{what} is in a side-car file ({rel}); load the recording from its path");
                }

                budget.Count();
                using var s = openSnapshot(rel);
                return budget.Add(ShellSnapshot.Load(s, limits, budget.Files), counted: true);
            }
            throw Bad($"{what} has no snapshot");
        }
        var rec = NewRecording(h, Snap(h.Start, "the start"), limits);
        ReadCalls(reader, rec, Snap, limits);
        return rec;
    }

    /// <summary>
    /// Counts snapshots and their files' bytes. Each snapshot is capped by the limits; this class caps them all together.
    /// </summary>
    private sealed class SnapshotBudget(ShellOptions limits)
    {
        private int _count;
        private long _bytes, _files;
        private readonly long _maxBytes = MaxSnapshotsFileSystems * limits.MaxFileSystemBytes;
        private readonly long _maxFiles = (long)MaxSnapshotsFileSystems * limits.MaxExtractEntries;

        /// <summary>
        /// Charges a snapshot's entries, from its manifest's list, before any is built. Directories and empty files cost no bytes.
        /// </summary>
        public void Files(int n)
        {
            if ((this._files += n) > this._maxFiles)
            {
                throw Bad($"the snapshots hold more than {this._maxFiles} files and directories together ({MaxSnapshotsFileSystems} x MaxExtractEntries)");
            }
        }

        public void Count()
        {
            if (++this._count > MaxSnapshots)
            {
                throw Bad($"more than {MaxSnapshots} snapshots");
            }
        }

        public ShellSnapshot Add(ShellSnapshot snap, bool counted = false)
        {
            if (!counted)
            {
                this.Count();
            }

            this.Bytes(snap.Fs.UsedBytes);
            return snap;
        }

        public void Bytes(long n)
        {
            if ((this._bytes += n) > this._maxBytes)
            {
                throw Bad($"the snapshots hold more than {this._maxBytes} bytes of files together ({MaxSnapshotsFileSystems} x MaxFileSystemBytes)");
            }
        }
    }

    private static Header ReadHeader(TextReader reader, string format, int version)
    {
        var first = reader.ReadLine() ?? throw Bad("the file is empty");
        // Check the version first, so that a newer format fails with that, not with whatever it changed.
        Probe p;
        try { p = JsonSerializer.Deserialize<Probe>(first, s_json) ?? throw Bad("no header"); }
        catch (JsonException e) { throw Bad("the header is not JSON: " + ShellSnapshot.JsonError(e)); }
        if (p.Format != format)
        {
            throw Bad($"the first line is not a {format} header");
        }

        if (p.Version > version)
        {
            throw new NotSupportedException($"{(format == HistoryFormat ? "history" : "recording")} format version {p.Version} is newer than this version of Topwater supports ({version}); upgrade Topwater to read it");
        }

        if (p.Version < 1)
        {
            throw Bad($"unknown format version {p.Version}");
        }

        try { return JsonSerializer.Deserialize<Header>(first, s_json)!; }
        catch (JsonException e) { throw Bad("bad header: " + ShellSnapshot.JsonError(e)); }
    }

    private static Recording NewRecording(Header h, ShellSnapshot start, ShellOptions limits)
    {
        var o = h.Options ?? throw Bad("options are missing");
        if (o.User != null && !ShellSnapshot.UserName.IsMatch(o.User))
        {
            throw Bad($"bad user {JsonSerializer.Serialize(o.User)}");
        }

        if (o.Hostname != null && !ShellSnapshot.HostName.IsMatch(o.Hostname))
        {
            throw Bad($"bad hostname {JsonSerializer.Serialize(o.Hostname)}");
        }

        var d = new ShellOptions();
        // The file's limits can lower the caller's (or the default) limits, but never raise them.
        static long Cap(long? file, long max) => Math.Clamp(file ?? max, 0, max);
        return new Recording(start, new ShellOptions
        {
            User = o.User ?? d.User, Hostname = o.Hostname ?? d.Hostname,
            StartTime = o.StartTime is { } st ? Time(st, "startTime") : null,
            RandomSeed = o.RandomSeed,
            MaxLoopIterations = (int)Cap(o.MaxLoopIterations, limits.MaxLoopIterations), MaxExtractBytes = Cap(o.MaxExtractBytes, limits.MaxExtractBytes),
            MaxExtractEntries = (int)Cap(o.MaxExtractEntries, limits.MaxExtractEntries),
            MaxCallDuration = CallDuration(o.MaxCallDurationMs, limits.MaxCallDuration),
            MaxFileSystemBytes = Cap(o.MaxFileSystemBytes, limits.MaxFileSystemBytes), MaxStringBytes = Cap(o.MaxStringBytes, limits.MaxStringBytes),
        })
        {
            Created = h.Created is { } c ? Time(c, "created") : default,
            TopwaterVersion = h.Topwater,
            Metadata = h.Metadata ?? new(StringComparer.Ordinal),
            AppCommands = h.AppCommands is { } names ? (names.Any(n => n is null) ? throw Bad("appCommands holds a null") : names) : [],
            Web = h.Web?.ToPolicy(),
        };
    }

    /// <summary>
    /// Gets the file's time limit (none when -1 or absent), capped by the caller's (none when <see cref="Timeout.InfiniteTimeSpan"/>).
    /// </summary>
    private static TimeSpan CallDuration(long? fileMs, TimeSpan limit)
    {
        if (fileMs is not { } file || file < 0)
        {
            return limit;
        }
        // int.MaxValue milliseconds is the longest that a cancellation timer takes.
        return TimeSpan.FromMilliseconds(limit == Timeout.InfiniteTimeSpan ? Math.Min(file, int.MaxValue) : Math.Min(file, (long)limit.TotalMilliseconds));
    }

    private static void ReadCalls(TextReader reader, Recording rec, Func<SnapshotRef?, string, ShellSnapshot?> snap, ShellOptions limits, Func<string?, long, string, byte[]>? blob = null)
    {
        int lineNo = 1;
        while (reader.ReadLine() is { } line)
        {
            // Every line counts, blank ones too, so a file of newlines stops here as early as a file of calls.
            if (++lineNo > limits.MaxExtractEntries + 1)
            {
                throw Bad($"more than {limits.MaxExtractEntries} calls (MaxExtractEntries)");
            }

            if (line.Length == 0)
            {
                continue;
            }

            CallEntry e;
            try { e = JsonSerializer.Deserialize<CallEntry>(line, s_json) ?? throw Bad($"line {lineNo} is null"); }
            catch (JsonException ex) { throw Bad($"line {lineNo} is not JSON: {ShellSnapshot.JsonError(ex)}"); }
            if (e.Command == null)
            {
                throw Bad($"line {lineNo} has no command");
            }

            if (e.Index < 0)
            {
                throw Bad($"line {lineNo}: bad index");
            }

            if (!(e.ElapsedMs is >= 0 and <= 1e12))
            {
                throw Bad($"line {lineNo}: bad elapsedMs");
            }

            if (e.Files?.Contains(null!) == true)
            {
                throw Bad($"line {lineNo}: null in files");
            }

            rec.Calls.Add(new RecordedCall(e.Index, e.Command, e.Stdout ?? "", e.Stderr ?? "", e.ExitCode, e.Trailer, TimeSpan.FromMilliseconds(e.ElapsedMs))
            {
                Time = e.Time is { } t ? Time(t, "time", $"line {lineNo}: ") : null,
                Files = e.Files,
                SnapshotAfter = e.Snapshot == null ? null : snap(e.Snapshot, $"call {e.Index}"),
                Web = e.Web?.Select((x, i) => x?.ToExchange(blob ?? ((_, _, w) => throw Bad($"{w}: web responses need a .topwater file")), $"line {lineNo} web {i}")
                    ?? throw Bad($"line {lineNo}: null in web")).ToList(),
                Mounts = e.Mounts == null ? null : MountExchanges(e.Mounts, $"line {lineNo} mounts", blob ?? ((_, _, w) => throw Bad($"{w}: source answers need a .topwater file"))),
            });
        }
    }

    private static DateTimeOffset Time(string s, string what, string where = "")
    {
        try { return new(ShellSnapshot.ParseTime(s, what), TimeSpan.Zero); }
        catch (InvalidDataException) { throw Bad($"{where}bad {what} {JsonSerializer.Serialize(s)}"); }
    }

    private static string? CurrentVersion => typeof(Shell).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    private sealed class Probe
    {
        public string? Format { get; set; }
        public int Version { get; set; }
    }

    private sealed class Header
    {
        public string? Format { get; set; }
        public int Version { get; set; }
        public string? Created { get; set; }
        public string? Topwater { get; set; }
        public OptionsEntry? Options { get; set; }
        public List<string>? AppCommands { get; set; }
        public Dictionary<string, string>? Metadata { get; set; }
        public WebEntry? Web { get; set; }
        public JsonNode? Mounts { get; set; }
        // Old JSON Lines recordings only.
        public SnapshotRef? Start { get; set; }
    }

    /// <summary>
    /// The web policy in the header: everything but the credentials' values and the handler.
    /// </summary>
    private sealed class WebEntry
    {
        public List<string>? Domains { get; set; }
        public List<string>? Methods { get; set; }
        public List<string>? ApprovalMethods { get; set; }
        public bool AllowHttp { get; set; }
        public long MaxResponseBytes { get; set; }
        public int MaxRequestsPerCall { get; set; }
        public int MaxRequests { get; set; }
        public long TimeoutMs { get; set; }
        public int MaxRedirects { get; set; }
        public bool ExplainBlocked { get; set; }
        public List<string>? Credentials { get; set; }

        public WebPolicy ToPolicy()
        {
            var policy = new WebPolicy
            {
                Domains = this.Domains ?? [], Methods = this.Methods ?? ["GET"], ApprovalMethods = this.ApprovalMethods ?? [], AllowHttp = this.AllowHttp, MaxResponseBytes = this.MaxResponseBytes,
                MaxRequestsPerCall = this.MaxRequestsPerCall, MaxRequests = this.MaxRequests, Timeout = TimeSpan.FromMilliseconds(Math.Clamp(this.TimeoutMs, 0, int.MaxValue)),
                MaxRedirects = this.MaxRedirects, ExplainBlocked = this.ExplainBlocked,
                Credentials = (this.Credentials ?? []).ToDictionary(h => h, _ => (Func<string>)(() => ""), StringComparer.OrdinalIgnoreCase),
            };
            try { _ = new WebSession(policy); }
            catch (ArgumentException e) { throw Bad("bad web policy: " + e.Message); }
            return policy;
        }
    }

    /// <summary>
    /// One request of a call and its response. The body is a blob.
    /// </summary>
    private sealed class ExchangeEntry
    {
        public string? Method { get; set; }
        public string? Url { get; set; }
        public int? Status { get; set; }
        public string? Reason { get; set; }
        public List<List<string>>? Headers { get; set; }
        public string? Body { get; set; }
        public long? Size { get; set; }
        public string? Error { get; set; }

        public static ExchangeEntry From(WebExchange x, ZipArchive zip, HashSet<string> written)
        {
            string? blob = null;
            if (x.Body.Length > 0)
            {
                blob = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(x.Body)).ToLowerInvariant();
                if (written.Add(blob))
                {
                    using (var s = zip.CreateEntry("blobs/" + blob, CompressionLevel.Fastest).Open())
                    {
                        s.Write(x.Body);
                    }
                }
            }
            // A refusal keeps the approver's reason, which the replay shows again.
            return x.Error != null && x.Status == 0 ? new() { Method = x.Method, Url = x.Url, Error = x.Error, Reason = x.Error == "refused" && x.Reason.Length > 0 ? x.Reason : null }
                : new() { Method = x.Method, Url = x.Url, Status = x.Status, Reason = x.Reason, Headers = [.. x.Headers.Select(h => new List<string> { h.Key, h.Value })], Body = blob, Size = x.Body.Length, Error = x.Error };
        }

        public WebExchange ToExchange(Func<string?, long, string, byte[]> blob, string where)
        {
            if (this.Method is not { Length: > 0 } m || this.Url is not { Length: > 0 } u)
            {
                throw Bad($"{where}: method and url are required");
            }

            if (this.Error is not (null or "resolve" or "blocked" or "refused" or "connect" or "timeout" or "tls" or "recv" or "partial" or "reset" or "weird" or "empty"))
            {
                throw Bad($"{where}: unknown error {JsonSerializer.Serialize(this.Error)}");
            }

            if (this.Error != null && this.Status == null)
            {
                return new(m, u, 0, this.Error == "refused" ? this.Reason ?? "" : "", [], []) { Error = this.Error }; // No answer. With a status, the response came in part.
            }

            if (this.Status is not (>= 100 and <= 999) || this.Size is not >= 0 || this.Headers?.Any(h => h is not { Count: 2 } || h.Contains(null!)) == true)
            {
                throw Bad($"{where}: bad response");
            }

            return new(m, u, this.Status.Value, this.Reason ?? "", [.. (this.Headers ?? []).Select(h => new KeyValuePair<string, string>(h[0], h[1]))], blob(this.Body, this.Size.Value, where)) { Error = this.Error };
        }
    }

    private static readonly string[] s_mountOps = ["list", "stat", "read", "write", "delete", "rename", "mkdir"];

    /// <summary>
    /// Writes one question that a mount asked its source, and the answer. A read's bytes are a blob.
    /// </summary>
    private static JsonObject MountExchangeEntry(MountExchange x, ZipArchive zip, HashSet<string> written)
    {
        var e = new JsonObject { ["mount"] = x.Mount, ["op"] = x.Op, ["path"] = x.Path };
        if (x.To != null)
        {
            e["to"] = x.To;
        }

        if (x.Entries != null)
        {
            e["entries"] = new JsonArray([.. x.Entries.Select(MountEntryJson)]);
        }

        if (x.Op == "stat" && x.Error == null)
        {
            e["entry"] = x.Entry == null ? null : MountEntryJson(x.Entry);
        }

        if (x.Body != null)
        {
            e["size"] = x.Body.Length;
            if (x.Body.Length > 0)
            {
                var blob = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(x.Body)).ToLowerInvariant();
                e["body"] = blob;
                if (written.Add(blob))
                {
                    using (var s = zip.CreateEntry("blobs/" + blob, CompressionLevel.Fastest).Open())
                    {
                        s.Write(x.Body);
                    }
                }
            }
        }
        if (x.Version != null)
        {
            e["version"] = x.Version;
        }

        if (x.Error != null)
        {
            e["error"] = x.Error;
        }

        if (x.Conflict)
        {
            e["conflict"] = true;
        }

        return e;
    }

    private static JsonObject MountEntryJson(MountEntry y)
    {
        var e = new JsonObject { ["name"] = y.Name, ["type"] = y.IsDir ? "dir" : "file" };
        if (y.Size is { } size)
        {
            e["size"] = size;
        }

        if (y.Modified is { } t)
        {
            e["mtime"] = ShellSnapshot.FormatTime(t);
        }

        e["version"] = y.Version;
        return e;
    }

    /// <summary>
    /// Reads recorded source exchanges and checks them: canonical paths, known operations, entries of the right shape, and bodies
    /// as blobs.
    /// </summary>
    private static List<MountExchange> MountExchanges(JsonNode? raw, string where, Func<string?, long, string, byte[]> blob)
    {
        if (raw == null)
        {
            return [];
        }

        if (raw is not JsonArray list)
        {
            throw Bad($"{where}: not a list");
        }

        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static long? Int(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out var l) ? l : null;
        string PathOf(JsonNode? n, string what) =>
            Str(n) is { Length: > 0 and <= 4096 } p && p[0] == '/' && !p.Contains('\0') && VirtualFileSystem.Normalize("/", p) == p ? p : throw Bad($"{where}: bad {what} {n?.ToJsonString() ?? "null"}");
        string? Version(JsonNode? n, string what) =>
            n == null ? null : Str(n) is { Length: <= MountManager.MaxVersion } v ? v : throw Bad($"{where}: bad {what}");
        MountEntry Entry(JsonNode? y)
        {
            if (y is not JsonObject o || Str(o["name"]) is not { } name || Str(o["type"]) is not ("dir" or "file")
                || (o["size"] != null && Int(o["size"]) is not >= 0) || (o["version"] != null && Str(o["version"]) == null))
            {
                throw Bad($"{where}: bad entry");
            }

            DateTime? mtime = o["mtime"] == null ? null : ShellSnapshot.ParseTime(Str(o["mtime"]), where + ": mtime");
            return new(name, Str(o["type"]) == "dir", Int(o["size"]), mtime, Version(o["version"], "version") ?? "");
        }
        var output = new List<MountExchange>();
        for (int i = 0; i < list.Count; i++)
        {
            var w = $"{where} {i}";
            if (list[i] is not JsonObject x || Str(x["op"]) is not { } op || !s_mountOps.Contains(op))
            {
                throw Bad($"{w}: not a mount exchange");
            }

            var error = x["error"];
            var conflict = x["conflict"];
            if ((error != null && Str(error) == null) || (conflict != null && conflict.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)))
            {
                throw Bad($"{w}: bad error");
            }

            if (x["entries"] is { } entries && entries is not JsonArray)
            {
                throw Bad($"{w}: entries is not a list");
            }

            var size = x["size"];
            if (size != null && Int(size) is not >= 0)
            {
                throw Bad($"{w}: bad size");
            }

            output.Add(new(PathOf(x["mount"], "mount"), op, PathOf(x["path"], "path"), op == "rename" ? PathOf(x["to"], "target") : null,
                x["entries"] is JsonArray es ? [.. es.Select(Entry)] : null, x["entry"] == null ? null : Entry(x["entry"]),
                size == null ? null : blob(Str(x["body"]), Int(size)!.Value, w), Version(x["version"], "version"), Str(error),
                conflict?.GetValue<bool>() ?? false));
        }
        return output;
    }

    private sealed class OptionsEntry
    {
        public string? User { get; set; }
        public string? Hostname { get; set; }
        public string? StartTime { get; set; }
        public int? RandomSeed { get; set; }
        public int? MaxLoopIterations { get; set; }
        public long? MaxExtractBytes { get; set; }
        public int? MaxExtractEntries { get; set; }
        public long? MaxCallDurationMs { get; set; }
        public long? MaxFileSystemBytes { get; set; }
        public long? MaxStringBytes { get; set; }
    }

    private sealed class SnapshotRef
    {
        public string? Embedded { get; set; }
        public string? File { get; set; }
    }

    private sealed class CallEntry
    {
        public int Index { get; set; }
        public string? Command { get; set; }
        public string? Stdout { get; set; }
        public string? Stderr { get; set; }
        public int ExitCode { get; set; }
        public string? Trailer { get; set; }
        public double ElapsedMs { get; set; }
        public string? Time { get; set; }
        public IReadOnlyList<string>? Files { get; set; }
        public List<ExchangeEntry?>? Web { get; set; }
        public JsonNode? Mounts { get; set; }
        // Old JSON Lines recordings only.
        public SnapshotRef? Snapshot { get; set; }
    }
}

/// <summary>
/// Represents one tool call: the command and what the shell returned.
/// </summary>
/// <param name="Index">The call's position in the recording.</param>
/// <param name="Command">The call's command line.</param>
/// <param name="Stdout">What the call wrote to standard output.</param>
/// <param name="Stderr">What the call wrote to standard error.</param>
/// <param name="ExitCode">The call's exit code.</param>
/// <param name="Trailer">The note that a safety limit added, if any.</param>
/// <param name="Elapsed">The wall time that the call took. It is never compared.</param>
public sealed record RecordedCall(int Index, string Command, string Stdout, string Stderr, int ExitCode, string? Trailer, TimeSpan Elapsed)
{
    /// <summary>
    /// Gets the machine right after this call, when the recording keeps a checkpoint here (it always does after the last call).
    /// </summary>
    public ShellSnapshot? SnapshotAfter { get; init; }
    /// <summary>
    /// Gets the shell's clock when the call started: the virtual clock on a deterministic shell.
    /// </summary>
    public DateTimeOffset? Time { get; init; }
    /// <summary>
    /// Gets the paths that the call added, changed or removed, sorted, or <see langword="null"/> when they are not known (for
    /// example, in an older recording).
    /// </summary>
    public IReadOnlyList<string>? Files { get; init; }
    /// <summary>
    /// Gets the web requests that the call made and what came back, in order, or <see langword="null"/> for none.
    /// </summary>
    public IReadOnlyList<WebExchange>? Web { get; init; }
    /// <summary>
    /// Gets what the call asked mounted sources and what they answered, in order, or <see langword="null"/> for none.
    /// </summary>
    public IReadOnlyList<MountExchange>? Mounts { get; init; }

    /// <summary>
    /// Gets the call's result as a <see cref="ShellResult"/>.
    /// </summary>
    public ShellResult Result => new(this.Stdout, this.Stderr, this.ExitCode) { Trailer = this.Trailer };

    /// <summary>
    /// Creates a recorded call from its position, command, result and wall time.
    /// </summary>
    /// <param name="index">The call's position in the recording.</param>
    /// <param name="command">The call's command line.</param>
    /// <param name="r">What the shell returned.</param>
    /// <param name="elapsed">The wall time that the call took.</param>
    /// <returns>The recorded call.</returns>
    public static RecordedCall From(int index, string command, ShellResult r, TimeSpan elapsed) =>
        new(index, command, r.Stdout, r.Stderr, r.ExitCode, r.Trailer, elapsed);
}

/// <summary>
/// Represents options for <see cref="Shell.StartRecording"/>.
/// </summary>
public sealed class RecordingOptions
{
    /// <summary>
    /// Gets free-form facts to store in the header, such as the model and task.
    /// </summary>
    public Dictionary<string, string> Metadata { get; init; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Gets how often to take a snapshot: after every Nth call, or never when 0. Snapshots let a viewer jump to a turn without
    /// running again from the start.
    /// </summary>
    public int SnapshotEvery { get; init; }
}

/// <summary>
/// Records every <see cref="Shell.RunAsync(string, CancellationToken)"/> call (and so also <see cref="BashTool.ExecuteAsync"/> and AsAIFunction) until stopped.
/// </summary>
public sealed class ShellRecorder : IDisposable
{
    private readonly Shell _shell;
    private readonly int _every;
    private readonly VirtualFileSystem.ChangeTracker _changes; // The paths that each call changed, without a snapshot per call.
    private bool _keepLast; // Whether the last call's snapshot stays once another call follows.

    internal ShellRecorder(Shell shell, RecordingOptions options)
    {
        this._shell = shell;
        this._every = options.SnapshotEvery;
        this._changes = new(shell.Fs);
        this.Recording = new Recording(shell.Snapshot(), shell.Options)
        {
            Metadata = new(options.Metadata, StringComparer.Ordinal),
            AppCommands = [.. shell.AppCommandNames()],
            MountStart = shell.MountTable.StartExchanges(),
        };
        shell.MountTable.TakeLog();
    }

    /// <summary>
    /// Gets the recording so far. It keeps growing until <see cref="Stop"/>.
    /// </summary>
    public Recording Recording { get; }

    internal void Add(string command, ShellResult result, TimeSpan elapsed, DateTimeOffset started, List<WebExchange>? web = null, List<MountExchange>? mounts = null)
    {
        this.Recording.Web ??= this._shell.Web?.Policy;
        int index = this.Recording.Calls.Count;
        // The last call always has a snapshot, so that a saved recording holds the end state. It is taken when first used (or
        // when recording stops), since the next call usually replaces it.
        // shortcut: A change made to the shell outside RunAsync after the last call, but before then, is in it too. Snapshot
        // every call again if a host needs that.
        if (index > 0 && !this._keepLast)
        {
            this.Recording.Calls[^1] = this.Recording.Calls[^1] with { SnapshotAfter = null };
        }

        this._keepLast = this._every > 0 && (index + 1) % this._every == 0;
        var after = this._keepLast ? this._shell.Snapshot() : new ShellSnapshot(this._shell.Snapshot, this._shell.Options.User, this._shell.Options.Hostname, this._shell.Now);
        this.Recording.Calls.Add(RecordedCall.From(index, command, result, elapsed) with { Time = started, Files = [.. this._changes.Changes().Where(p => !this._shell.IsOverflowPath(p))], SnapshotAfter = after, Web = web is { Count: > 0 } ? web : null, Mounts = mounts is { Count: > 0 } ? mounts : null });
    }

    /// <summary>
    /// Snapshots the machine now and attaches it to the last call, as a mark that a viewer can jump to.
    /// </summary>
    public void SnapshotNow()
    {
        var now = this._shell.Snapshot();
        this._changes.Changes(); // The next call's files are measured from here.
        if (this.Recording.Calls.Count == 0) { this.Recording.Start = now; return; }
        this.Recording.Calls[^1] = this.Recording.Calls[^1] with { SnapshotAfter = now };
        this._keepLast = true;
    }

    /// <summary>
    /// Stops recording. Later calls are not added.
    /// </summary>
    public void Stop()
    {
        if (this._shell.Recorder != this)
        {
            return;
        }

        this._shell.Recorder = null;
        if (this.Recording.Calls.Count > 0)
        {
            this.Recording.Calls[^1].SnapshotAfter?.Build();
        }
    }

    /// <summary>
    /// Stops recording, as <see cref="Stop"/> does.
    /// </summary>
    public void Dispose() => this.Stop();

    /// <summary>
    /// Saves the recording so far to a stream.
    /// </summary>
    /// <param name="stream">The stream to write to. It is left open.</param>
    public void Save(Stream stream) => this.Recording.Save(stream);
    /// <summary>
    /// Saves the recording so far to a file.
    /// </summary>
    /// <param name="path">The path of the file to write.</param>
    public void Save(string path) => this.Recording.Save(path);
}

/// <summary>
/// Represents something that a recording can be replayed against, such as a Topwater shell (<see cref="ShellTarget"/>) or a
/// real container.
/// </summary>
public interface IReplayTarget : IAsyncDisposable
{
    /// <summary>
    /// Gets a short name for reports, such as "topwater 0.1.0" or "docker ubuntu:24.04".
    /// </summary>
    string Name { get; }
    /// <summary>
    /// Runs one tool call. State (files, working directory, variables) carries over to the next call.
    /// </summary>
    /// <param name="command">The command line to run.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>What the call returned.</returns>
    Task<ShellResult> RunAsync(string command, CancellationToken cancellationToken = default);
}

/// <summary>
/// Replays on a Topwater shell of this version.
/// </summary>
/// <remarks>
/// Build one with <see cref="Recording.CreateShell(Action{Shell}, ShellSnapshot)"/> for the recording's start, or from any shell.
/// </remarks>
/// <param name="shell">The shell that the calls run on.</param>
/// <param name="name">The name for reports, or <see langword="null"/> for "topwater" and this version.</param>
public sealed class ShellTarget(Shell shell, string? name = null) : IReplayTarget
{
    /// <summary>
    /// Gets the shell that the calls run on.
    /// </summary>
    public Shell Shell { get; } = shell;
    /// <inheritdoc/>
    public string Name { get; } = name ?? "topwater " + typeof(Shell).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];
    /// <inheritdoc/>
    public Task<ShellResult> RunAsync(string command, CancellationToken cancellationToken = default) => this.Shell.RunAsync(command, cancellationToken);
    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Specifies the parts of a call's result that a replay compares.
/// </summary>
[Flags]
public enum ReplayFields
{
    /// <summary>
    /// Compare nothing.
    /// </summary>
    None = 0,
    /// <summary>
    /// Compare standard output.
    /// </summary>
    Stdout = 1,
    /// <summary>
    /// Compare standard error.
    /// </summary>
    Stderr = 2,
    /// <summary>
    /// Compare the exit code.
    /// </summary>
    ExitCode = 4,
    /// <summary>
    /// Compare the note that a safety limit adds (<see cref="ShellResult.Trailer"/>).
    /// </summary>
    Trailer = 8,
    /// <summary>
    /// Compare all four.
    /// </summary>
    All = Stdout | Stderr | ExitCode | Trailer
}

/// <summary>
/// Represents options for how a recording is replayed and compared.
/// </summary>
public sealed class ReplayOptions
{
    /// <summary>
    /// Gets what to compare. The default is all four fields.
    /// </summary>
    public ReplayFields Fields { get; init; } = ReplayFields.All;
    /// <summary>
    /// Gets the function applied to both sides' standard output, standard error and trailer before comparing, or
    /// <see langword="null"/> to compare exactly. See <see cref="ReplayNormalizers"/>.
    /// </summary>
    public Func<string, string>? Normalize { get; init; }
    /// <summary>
    /// Gets the number of differing calls after which the replay stops. The rest of the recording isn't run.
    /// </summary>
    public int StopAfter { get; init; } = int.MaxValue;
    /// <summary>
    /// Gets the callback that runs after each call is replayed, for progress output.
    /// </summary>
    public Action<ReplayedCall>? OnCall { get; init; }
}

/// <summary>
/// Provides normalizers for <see cref="ReplayOptions.Normalize"/>, which hide things that differ between runs without meaning anything.
/// </summary>
public static class ReplayNormalizers
{
    private static readonly (System.Text.RegularExpressions.Regex Pattern, string Replacement)[] s_volatileRules =
    [
        (new(@"\b\d{4}-\d\d-\d\d[T ]\d\d:\d\d(:\d\d(\.\d+)?)?(Z|\s?[+-]\d\d:?\d\d)?"), "<time>"),
        (new(@"\b(Mon|Tue|Wed|Thu|Fri|Sat|Sun),? +(\d\d? +)?(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)( +\d\d?)?( +\d{4})? +\d\d:\d\d:\d\d( +[A-Z]{3,4}| +[+-]\d{4})?( +\d{4})?"), "<date>"),
        (new(@"\b(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec) +\d\d? +(\d\d:\d\d|\d{4})\b"), "<mtime>"),
        (new(@"\b1[5-9]\d{8}(\.\d+)?\b"), "<epoch>"),
        (new(@"/tmp/tmp\.[A-Za-z0-9]{10}\b"), "/tmp/tmp.<random>"),
        (new(@"(real|user|sys)\t\d+m\d+\.\d+s"), "$1\t<duration>"),
        (new(@"\bup +\d+ (days?|min)[^,\n]*,( +\d+:\d\d,)?"), "up <uptime>,"),
    ];

    /// <summary>
    /// Replaces times and dates (ISO, <c>date</c>, <c>ls -l</c>), epoch seconds, mktemp names, <c>time</c> durations and uptimes
    /// with placeholders.
    /// </summary>
    /// <param name="text">The text to normalize.</param>
    /// <returns>The normalized text.</returns>
    public static string Volatile(string text)
    {
        foreach (var (pattern, replacement) in s_volatileRules)
        {
            text = pattern.Replace(text, replacement);
        }

        return text;
    }

    /// <summary>
    /// Normalizes line endings, and removes trailing whitespace on each line and trailing blank lines.
    /// </summary>
    /// <param name="text">The text to normalize.</param>
    /// <returns>The normalized text.</returns>
    public static string Whitespace(string text) =>
        string.Join('\n', text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).TrimEnd('\n');

    /// <summary>
    /// Combines normalizers into one that applies each in turn.
    /// </summary>
    /// <param name="normalizers">The normalizers to apply, in order.</param>
    /// <returns>The combined normalizer.</returns>
    public static Func<string, string> Chain(params Func<string, string>[] normalizers) => s => normalizers.Aggregate(s, (t, f) => f(t));
}

/// <summary>
/// Represents one field of one call that came back different.
/// </summary>
/// <param name="Index">The call's position in the recording.</param>
/// <param name="Command">The call's command line.</param>
/// <param name="Field">The field's name: "exitCode", "stdout", "stderr" or "trailer".</param>
/// <param name="Expected">What the recording holds.</param>
/// <param name="Actual">What the target returned.</param>
public sealed record ReplayDifference(int Index, string Command, string Field, string Expected, string Actual);

/// <summary>
/// Represents one call as it was replayed.
/// </summary>
/// <param name="Expected">The recorded call.</param>
/// <param name="Actual">What the target returned.</param>
/// <param name="Differences">How the two differ. It is empty when they match.</param>
public sealed record ReplayedCall(RecordedCall Expected, ShellResult Actual, IReadOnlyList<ReplayDifference> Differences);

/// <summary>
/// Represents the outcome of a replay: for each call, what came back and how it differed from the recording.
/// </summary>
/// <param name="target">The name of the target replayed against.</param>
/// <param name="recordedCalls">How many calls the recording holds.</param>
/// <param name="calls">The calls that ran.</param>
/// <param name="warnings">What the replay could not reproduce faithfully.</param>
public sealed class ReplayReport(string target, int recordedCalls, IReadOnlyList<ReplayedCall> calls, IReadOnlyList<string> warnings)
{
    /// <summary>
    /// Gets the name of the target replayed against (<see cref="IReplayTarget.Name"/>).
    /// </summary>
    public string Target { get; } = target;
    /// <summary>
    /// Gets how many calls the recording holds.
    /// </summary>
    public int RecordedCalls { get; } = recordedCalls;
    /// <summary>
    /// Gets the calls that ran. There are fewer than were recorded if <see cref="ReplayOptions.StopAfter"/> cut the replay short.
    /// </summary>
    public IReadOnlyList<ReplayedCall> Calls { get; } = calls;
    /// <summary>
    /// Gets what the replay could not reproduce faithfully, such as app commands that the target lacks.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; } = warnings;
    /// <summary>
    /// Gets every difference, call by call.
    /// </summary>
    public IEnumerable<ReplayDifference> Differences => this.Calls.SelectMany(c => c.Differences);
    /// <summary>
    /// Gets a value indicating whether every recorded call ran and none differed.
    /// </summary>
    public bool Matches => this.Calls.Count == this.RecordedCalls && this.Calls.All(c => c.Differences.Count == 0);
    /// <summary>
    /// Gets the normalizer that the comparison used, so that the summary points at a line that really differs.
    /// </summary>
    public Func<string, string>? Normalize { get; init; }

    /// <summary>
    /// Returns a readable summary: one block per differing call, showing the first line that differs in each field.
    /// </summary>
    /// <returns>The summary.</returns>
    public override string ToString()
    {
        var sb = new StringBuilder();
        int bad = this.Calls.Count(c => c.Differences.Count > 0);
        sb.Append(CultureInfo.InvariantCulture, $"replay on {this.Target}: {this.Calls.Count - bad}/{this.RecordedCalls} calls match");
        if (this.Calls.Count < this.RecordedCalls)
        {
            sb.Append(CultureInfo.InvariantCulture, $" (stopped after {this.Calls.Count})");
        }

        sb.Append('\n');
        foreach (var w in this.Warnings)
        {
            sb.Append("warning: ").Append(w).Append('\n');
        }

        foreach (var c in this.Calls.Where(c => c.Differences.Count > 0))
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n#{c.Expected.Index} $ {Clip(c.Expected.Command.Replace("\n", "\\n"), 200)}\n");
            foreach (var d in c.Differences)
            {
                sb.Append(this.Describe(d));
            }
        }
        return sb.ToString();
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    private string Describe(ReplayDifference d)
    {
        if (d.Field == "exitCode")
        {
            return $"  exit code: expected {d.Expected}, got {d.Actual}\n";
        }

        var e = d.Expected.Split('\n');
        var a = d.Actual.Split('\n');
        int i = 0;
        while (i < e.Length && i < a.Length && (e[i] == a[i] || this.Normalize is { } n && n(e[i]) == n(a[i])))
        {
            i++;
        }

        string Line(string[] lines) => i < lines.Length ? JsonSerializer.Serialize(Clip(lines[i], 300)) : "(end)";
        return $"  {d.Field} line {i + 1}: expected {Line(e)}\n  {new string(' ', d.Field.Length)} {new string(' ', (i + 1).ToString(CultureInfo.InvariantCulture).Length + 5)}   got {Line(a)}\n";
    }
}

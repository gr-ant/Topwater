// Copyright (c) Grant Miller. Licensed under the MIT License.

// The audit trail: one hash-chained record per call, written to the host's sink, and a verifier. See docs/audit.md.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Topwater;

/// <summary>
/// Configures the audit trail: one tamper-evident record per <see cref="Shell.RunAsync(string, System.Threading.CancellationToken)"/> call, written to a sink the host
/// owns. See docs/audit.md.
/// </summary>
/// <remarks>
/// Each record is one line of ASCII JSON that holds the previous record's MAC, so a record that is edited, removed, moved or
/// copied within a chain breaks it at that line (<see cref="AuditLog.Verify"/>). A whole chain can still be removed or added:
/// keep each shell's <see cref="Shell.AuditChain"/> and <see cref="Shell.AuditHead"/> elsewhere and compare them with
/// <see cref="AuditVerification.Heads"/>. Without a <see cref="Key"/>, anyone can recompute
/// the chain: keep a key, or store <see cref="Shell.AuditHead"/> where the log's writer can't change it.
/// </remarks>
[Experimental("TW007")]
public sealed class AuditOptions
{
    /// <summary>
    /// Gets the sink that receives each record as one line of JSON, without a line ending.
    /// </summary>
    /// <remarks>
    /// It is called on the thread running the call, after the call ends, one record at a time per shell and in the order of
    /// the records' numbers; it must not run the shell. A sink that several shells share must be thread-safe. An exception it throws
    /// goes to <see cref="ShellOptions.OnHostError"/>; the chain still moves on, so the missing record shows when the log is
    /// verified (and see <see cref="StopOnSinkFailure"/>).
    /// </remarks>
    public required Action<string> Sink { get; init; }

    /// <summary>
    /// Gets the key for HMAC-SHA256 over each record, at least 16 bytes; or <see langword="null"/> (the default) for plain
    /// SHA-256, which shows accidental damage but not a rewrite by someone who can recompute it.
    /// </summary>
    /// <remarks>
    /// The shell copies the key when it is created. Keep it out of the agent's reach (for example in Azure Key Vault); the
    /// same key verifies the log.
    /// </remarks>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "A key is bytes; the shell copies it.")]
    public byte[]? Key { get; init; }

    /// <summary>
    /// Gets who the agent acts for, written into every record (for example the MCP server's principal,
    /// <c>entra:TENANT:OBJECT</c>); or <see langword="null"/>.
    /// </summary>
    public string? Principal { get; init; }

    /// <summary>
    /// Gets a value indicating whether records hold the command text and full URLs (with query and fragment). By default
    /// they hold only the command's SHA-256 and each URL's scheme, host, port and path, since what the agent typed may
    /// carry data.
    /// </summary>
    public bool IncludeSensitiveData { get; init; }

    /// <summary>
    /// Gets a value indicating whether a call is refused, without running, after the sink failed. The refusal is itself
    /// written to the sink, and once a record gets through, calls run again. The default is <see langword="false"/>.
    /// </summary>
    public bool StopOnSinkFailure { get; init; }
}

/// <summary>
/// Represents the result of <see cref="AuditLog.Verify"/>.
/// </summary>
/// <param name="IsValid">Whether every chain in the log is whole.</param>
/// <param name="Records">The number of records read.</param>
/// <param name="FirstBadLine">The 1-based number of the first line that breaks a chain, or <see langword="null"/>.</param>
/// <param name="Problem">What is wrong with that line, or <see langword="null"/>.</param>
/// <param name="Heads">
/// Each chain's id and the MAC of its last good record, to compare with <see cref="Shell.AuditHead"/> values stored
/// elsewhere: a log whose tail was cut off still verifies, but ends at an older head.
/// </param>
[Experimental("TW007")]
public sealed record AuditVerification(bool IsValid, int Records, int? FirstBadLine, string? Problem, IReadOnlyDictionary<string, string> Heads);

/// <summary>
/// Checks audit logs written by shells with <see cref="ShellOptions.Audit"/>.
/// </summary>
[Experimental("TW007")]
public static class AuditLog
{
    /// <summary>
    /// The longest line <see cref="Verify"/> reads; a record is far shorter.
    /// </summary>
    private const int MaxLineChars = 1 << 20;

    private const string MacField = ",\"mac\":\"";

    /// <summary>
    /// Checks every chain in a log: each record's MAC, that its sequence number follows the one before in its chain, and
    /// that it holds that record's MAC. Records of several shells may be interleaved; blank lines are skipped.
    /// </summary>
    /// <param name="lines">The log's lines, in order.</param>
    /// <param name="key">The <see cref="AuditOptions.Key"/> the shells used, or <see langword="null"/> when they used none.</param>
    /// <returns>Whether the log is whole and, if not, the first line that isn't.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="lines"/> is <see langword="null"/>.</exception>
    public static AuditVerification Verify(IEnumerable<string> lines, byte[]? key = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var heads = new Dictionary<string, (long Seq, string Mac)>(StringComparer.Ordinal);
        int number = 0, records = 0;
        AuditVerification Bad(string problem) => new(false, records, number, problem, Snapshot(heads));
        foreach (var raw in lines)
        {
            number++;
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (raw.Length > MaxLineChars)
            {
                return Bad("line too long");
            }

            var line = raw.TrimEnd('\r', '\n');
            int at = line.LastIndexOf(MacField, StringComparison.Ordinal);
            if (at < 0 || line.Length != at + MacField.Length + 64 + 2 || !line.EndsWith("\"}", StringComparison.Ordinal))
            {
                return Bad("no MAC");
            }

            var body = line[..at];
            if (body.Any(c => c > 0x7e || c < 0x20))
            {
                return Bad("not ASCII");
            }

            var mac = line.Substring(at + MacField.Length, 64);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Mac(key, Encoding.ASCII.GetBytes(body))), Encoding.ASCII.GetBytes(mac)))
            {
                return Bad("MAC does not match");
            }

            string chain, prev;
            long seq;
            try
            {
                using var doc = JsonDocument.Parse(body + "}");
                var root = doc.RootElement;
                if (root.GetProperty("v").GetInt32() != AuditTrail.Version)
                {
                    return Bad("unknown version");
                }

                chain = root.GetProperty("chain").GetString() ?? "";
                seq = root.GetProperty("seq").GetInt64();
                prev = root.GetProperty("prev").GetString() ?? "";
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return Bad("not a record");
            }

            var (lastSeq, lastMac) = heads.TryGetValue(chain, out var head) ? head : (0, AuditTrail.Genesis);
            if (seq != lastSeq + 1)
            {
                return Bad(lastSeq == 0 ? $"chain {chain} starts at {seq}, not 1" : $"expected record {lastSeq + 1} of chain {chain}, found {seq}");
            }

            if (prev != lastMac)
            {
                return Bad("previous MAC does not match");
            }

            heads[chain] = (seq, mac);
            records++;
        }

        return new(true, records, null, null, Snapshot(heads));
    }

    private static Dictionary<string, string> Snapshot(Dictionary<string, (long Seq, string Mac)> heads) =>
        heads.ToDictionary(h => h.Key, h => h.Value.Mac, StringComparer.Ordinal);

    internal static string Mac(byte[]? key, byte[] data) =>
        Convert.ToHexString(key is null ? SHA256.HashData(data) : HMACSHA256.HashData(key, data)).ToLowerInvariant();
}

/// <summary>
/// One shell's audit chain, and the events of the call running now.
/// </summary>
internal sealed class AuditTrail
{
    public const int Version = 1;
    public static readonly string Genesis = new('0', 64);

    /// <summary>
    /// The most entries of each kind one record lists; the rest are only counted.
    /// </summary>
    internal const int MaxEntries = 64;

    /// <summary>
    /// The longest string a record holds, in characters before JSON escaping (which can make each one six bytes).
    /// </summary>
    private const int MaxText = 256;

    /// <summary>
    /// Once a record is this long, its lists stop and count the rest, so a record stays far below
    /// <see cref="AuditLog"/>'s line limit and the size of a log ingestion request.
    /// </summary>
    internal const int MaxListBytes = 48 * 1024;

    private readonly AuditOptions _options;
    private readonly byte[]? _key;
    private readonly object _lock = new();
    private long _seq;
    private string _prev = Genesis;
    // The call's events live in its own async flow, so a call run inside it (or alongside it, by an approver that ran
    // past its wait) collects its own.
    private readonly System.Threading.AsyncLocal<Call?> _call = new();

    public AuditTrail(AuditOptions options)
    {
        if (options.Sink is null)
        {
            throw new ArgumentException("Audit.Sink must be set", nameof(options));
        }

        if (options.Key is { Length: < 16 })
        {
            throw new ArgumentException("Audit.Key must be at least 16 bytes", nameof(options));
        }

        this._options = options;
        this._key = options.Key?.ToArray();
    }

    public string ChainId { get; } = Guid.NewGuid().ToString("N");

    public string Head
    {
        get
        {
            lock (this._lock)
            {
                return this._prev;
            }
        }
    }

    /// <summary>
    /// Gets whether the last record failed to reach the sink, so that under <see cref="AuditOptions.StopOnSinkFailure"/> the
    /// next call is refused.
    /// </summary>
    public bool Refusing => this._options.StopOnSinkFailure && this.SinkFailed;

    private bool SinkFailed { get; set; }

    /// <summary>
    /// Starts collecting a call's events in the current async flow; the caller's flow keeps its own when the call returns.
    /// </summary>
    public void Begin() => this._call.Value = new();

    public void NoteEffect(EffectRequest request, EffectDecision decision, bool repeat)
    {
        var target = request.Kind == EffectKind.Tool ? Cut(request.Target) : this.Url(request.Target);
        this._call.Value?.Add(true, new Effect(request.Kind, Cut(request.Program), Cut(request.Method), target, request.BodyDigest, request.BodyLength,
            decision.Approved, decision.Reason is null ? null : Cut(decision.Reason), repeat));
    }

    public void NoteLabel(string sink, string data, string action) => this._call.Value?.Add(false, new Violation(Cut(sink), data, action));

    /// <summary>
    /// Writes the call's record.
    /// </summary>
    /// <returns>The exception the sink threw, or <see langword="null"/>.</returns>
    public Exception? End(string commandLine, ShellResult? result, string? limit, string? fault, bool refused, IReadOnlyList<WebExchange>? web, string? tool = null)
    {
        var call = this._call.Value ?? new();
        this._call.Value = null;
        lock (this._lock) // The sink runs under the lock too, so records reach it in the order of their numbers.
        {
            var body = this.Body(call, commandLine, result, limit, fault, refused, web, tool);
            var mac = AuditLog.Mac(this._key, body);
            var line = Encoding.ASCII.GetString(body) + ",\"mac\":\"" + mac + "\"}";
            this._prev = mac;
            try
            {
                this._options.Sink(line);
                this.SinkFailed = false;
                return null;
            }
            catch (Exception e)
            {
                this.SinkFailed = true;
                return e;
            }
        }
    }

    /// <summary>
    /// Writes everything of the record but its MAC and closing brace: the bytes the MAC covers. Called under the lock.
    /// </summary>
    private byte[] Body(Call call, string commandLine, ShellResult? result, string? limit, string? fault, bool refused, IReadOnlyList<WebExchange>? web, string? tool)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer)) // The default encoder writes ASCII only, so a record is one safe line.
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteString("chain", this.ChainId);
            w.WriteNumber("seq", ++this._seq);
            w.WriteString("time", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            if (this._options.Principal is { } principal)
            {
                w.WriteString("principal", Cut(principal));
            }

            if (tool is not null)
            {
                w.WriteString("tool", tool); // A host tool that works on the machine without a command line (Topwater.Agents).
            }

            w.WriteString("command_sha256", Sha(commandLine));
            if (this._options.IncludeSensitiveData)
            {
                w.WriteString("command", EffectGate.Show(commandLine, EffectGate.MaxPreviewChars));
            }

            if (refused)
            {
                w.WriteBoolean("refused", true);
            }

            if (result is null)
            {
                w.WriteBoolean("cancelled", true); // The call threw or was cancelled: there is no result.
            }
            else
            {
                w.WriteNumber("exit", result.ExitCode);
                w.WriteNumber("stdout_bytes", Encoding.UTF8.GetByteCount(result.Stdout));
                w.WriteString("stdout_sha256", Sha(result.Stdout));
                w.WriteNumber("stderr_bytes", Encoding.UTF8.GetByteCount(result.Stderr));
                w.WriteString("stderr_sha256", Sha(result.Stderr));
                w.WriteString("tool_output_sha256", Sha(result.ToShownText()));
            }

            if (limit is not null)
            {
                w.WriteString("limit", limit);
            }

            if (fault is not null)
            {
                w.WriteString("fault", Cut(fault));
            }

            var exchanges = web ?? [];
            WriteList(w, "web", exchanges.Take(MaxEntries), exchanges.Count, x =>
            {
                w.WriteString("method", Cut(x.Method));
                w.WriteString("url", this.Url(x.Url));
                w.WriteNumber("status", x.Status);
                if (x.Error is { } error)
                {
                    w.WriteString("error", error);
                }
            });
            WriteList(w, "effects", call.Effects, call.Effects.Count + call.DroppedEffects, e =>
            {
                w.WriteString("kind", e.Kind.ToString().ToLowerInvariant());
                w.WriteString("program", e.Program);
                w.WriteString("method", e.Method);
                w.WriteString("target", e.Target);
                w.WriteString("body_sha256", e.BodyDigest);
                w.WriteNumber("body_bytes", e.BodyLength);
                w.WriteBoolean("approved", e.Approved);
                if (e.Reason is not null)
                {
                    w.WriteString("reason", e.Reason);
                }

                if (e.Repeat)
                {
                    w.WriteBoolean("repeat", true);
                }
            });
            WriteList(w, "labels", call.Labels, call.Labels.Count + call.DroppedLabels, v =>
            {
                w.WriteString("sink", v.Sink);
                w.WriteString("data", v.Data);
                w.WriteString("action", v.Action);
            });
            w.WriteString("prev", this._prev);
            w.WriteEndObject();
        }

        return buffer.WrittenSpan[..^1].ToArray(); // Without the closing brace: the MAC field goes before it.
    }

    private static void WriteList<T>(Utf8JsonWriter w, string name, IEnumerable<T> items, int total, Action<T> write)
    {
        int shown = 0;
        foreach (var item in items)
        {
            if (w.BytesCommitted + w.BytesPending > MaxListBytes)
            {
                break;
            }

            if (shown == 0)
            {
                w.WriteStartArray(name);
            }

            w.WriteStartObject();
            write(item);
            w.WriteEndObject();
            shown++;
        }

        if (shown > 0)
        {
            w.WriteEndArray();
        }

        if (total > shown)
        {
            w.WriteNumber(name + "_dropped", total - shown);
        }
    }

    /// <summary>
    /// Returns a URL as a record shows it: whole with <see cref="AuditOptions.IncludeSensitiveData"/>, otherwise without its
    /// user info, query and fragment.
    /// </summary>
    private string Url(string url)
    {
        if (this._options.IncludeSensitiveData)
        {
            return Cut(url);
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? Cut(uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped))
            : "(not shown)";
    }

    private static string Cut(string text) => EffectGate.Show(text, MaxText);

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private sealed record Effect(EffectKind Kind, string Program, string Method, string Target, string BodyDigest, long BodyLength, bool Approved, string? Reason, bool Repeat);

    private sealed record Violation(string Sink, string Data, string Action);

    private sealed class Call
    {
        public List<Effect> Effects { get; } = [];
        public List<Violation> Labels { get; } = [];
        public int DroppedEffects { get; private set; }
        public int DroppedLabels { get; private set; }

        public void Add(bool effect, object item)
        {
            lock (this)
            {
                if (effect && this.Effects.Count < MaxEntries)
                {
                    this.Effects.Add((Effect)item);
                }
                else if (effect)
                {
                    this.DroppedEffects++;
                }
                else if (this.Labels.Count < MaxEntries)
                {
                    this.Labels.Add((Violation)item);
                }
                else
                {
                    this.DroppedLabels++;
                }
            }
        }
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

// A folder of a Mirage server the host runs (docs/connectors/mirage.md): Mirage's own integrations (Notion, Slack, S3,
// Postgres, ...) appear as ordinary files, read and written through its HTTP API. Our own client, written from Mirage's
// published API reference and black-box runs; no Mirage code. The token never reaches the agent and is sent only to the
// server the host named.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static Topwater.Connectors.ConnectorCommon;

namespace Topwater.Connectors;

/// <summary>
/// Says which Mirage server, workspace and folder a <see cref="MirageSource"/> mounts.
/// </summary>
[Experimental("TW009")]
public sealed class MirageOptions
{
    /// <summary>
    /// Gets the server's base URL, such as <c>http://127.0.0.1:8765</c>. Plain http is accepted only for a loopback host.
    /// </summary>
    public required string ServerUrl { get; init; }

    /// <summary>
    /// Gets the id of the Mirage workspace to mount. The host creates the workspace and its integrations in Mirage.
    /// </summary>
    public required string Workspace { get; init; }

    /// <summary>
    /// Gets the folder of the workspace that becomes the mount's root, such as <c>/notion</c>. The default is <c>/</c>.
    /// </summary>
    public string Root { get; init; } = "/";

    /// <summary>
    /// Gets your name for the mount in snapshots. It defaults to the workspace and root, and must never be a secret.
    /// </summary>
    public string? Id { get; init; }

    /// <summary>
    /// Gets the handler that sends the requests.
    /// </summary>
    /// <remarks>
    /// The default is the network, never following redirects and refusing loopback and internal addresses, like the shell's
    /// web access. A server on this machine (the usual setup) therefore needs a handler you supply, for example
    /// <c>new SocketsHttpHandler { AllowAutoRedirect = false }</c>; that is your opt-in to reach it. A handler that follows
    /// redirects is refused.
    /// </remarks>
    public HttpMessageHandler? Transport { get; init; }

    /// <summary>
    /// Gets the time limit of one request.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets the most requests a second, or <see langword="null"/> for no spacing.
    /// </summary>
    public double? Rate { get; init; }

    /// <summary>
    /// Gets a value indicating whether a server whose API version is not in <see cref="MirageSource.SupportedVersions"/> may
    /// be used anyway. The default, <see langword="false"/>, refuses it when the mount connects.
    /// </summary>
    public bool AllowUntestedVersion { get; init; }
}

/// <summary>
/// A mount source for one folder of a Mirage server's workspace (docs/connectors/mirage.md).
/// </summary>
/// <remarks>
/// <para>
/// On its first call the source asks the server for its API version (<c>info.version</c> of <c>/openapi.json</c>; Mirage
/// reports no package version) and refuses one that isn't in <see cref="SupportedVersions"/>, unless
/// <see cref="MirageOptions.AllowUntestedVersion"/> is set. It then reads which Mirage integration holds the root, for
/// <see cref="Description"/>.
/// </para>
/// <para>
/// The mount sends no per-request precondition, so a version check before a write, delete or rename leaves a short
/// window in which a change made elsewhere is overwritten (unless Mirage refuses it as a stale write). Reads ask for the
/// stored bytes. Mirage's own policies apply on top of Topwater's: its refusals reach the agent as "Mirage refused".
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var source = new MirageSource(_ => ValueTask.FromResult(token), new MirageOptions
/// {
///     ServerUrl = "http://127.0.0.1:8765", Workspace = "team", Root = "/notion",
///     Transport = new SocketsHttpHandler { AllowAutoRedirect = false },
/// });
/// await shell.MountAsync("/mnt/notion", source, MountMode.Staged);
/// </code>
/// </example>
[Experimental("TW009")]
public sealed partial class MirageSource : IMountSource, IDescribedSource
{
    internal const int MaxLayout = 4000; // The characters of layout text kept.
    internal const int MaxDocument = 256 * 1024; // The bytes of a VFS.md read.
    internal const int MaxDescription = 150;
    internal const int MaxParallel = 8; // The stats a listing sends at once.

    [GeneratedRegex("^[A-Za-z0-9._-]{1,128}$")]
    private static partial Regex WorkspacePattern();

    // What the agent sees (the framework puts "mount: <machine path>: " before an apply failure).
    internal static readonly Dictionary<string, string> Messages = new()
    {
        ["token"] = "Mirage refused the token (HTTP 401)",
        ["denied"] = "{path}: Mirage refused: {reason}",
        ["missing"] = "{path}: No such file or directory",
        ["exists"] = "{path}: File exists",
        ["changed"] = "{path}: changed in Mirage since it was read",
        ["deleted"] = "{path}: deleted in Mirage since it was read",
        ["errno"] = "{path}: {text}",
        ["tooLarge"] = "{path}: File too large",
        ["refused"] = "{path}: Mirage refused the request (HTTP {status} {code})",
        ["failed"] = "{path}: Mirage failed (HTTP {status})",
        ["version"] = "the Mirage server's API version is {version}; this mount is tested with {supported} (set AllowUntestedVersion to try it)",
        ["notMirage"] = "the server at the mount's URL doesn't describe itself as a Mirage server",
        ["noWorkspace"] = "Mirage has no workspace {workspace}",
        ["gone"] = "Mirage no longer has this mount's workspace",
        ["rootNotDir"] = "the mount's root {root} is not a folder in Mirage",
    };

    // Mirage's errno values, as the text a program prints for them.
    private static readonly Dictionary<string, string> s_errno = new(StringComparer.Ordinal)
    {
        ["ENOENT"] = "No such file or directory", ["EISDIR"] = "Is a directory", ["ENOTDIR"] = "Not a directory",
        ["EEXIST"] = "File exists", ["ENOTEMPTY"] = "Directory not empty", ["EXDEV"] = "Invalid cross-device link",
        ["EACCES"] = "Permission denied", ["EPERM"] = "Operation not permitted", ["EROFS"] = "Read-only file system",
        ["ENOSPC"] = "No space left on device", ["EFBIG"] = "File too large", ["ENAMETOOLONG"] = "File name too long",
        ["EINVAL"] = "Invalid argument", ["ENOTSUP"] = "Operation not supported", ["EOPNOTSUPP"] = "Operation not supported",
    };

    // What a folder holds, by Mirage integration; the rest say "<name> data".
    private static readonly Dictionary<string, string> s_kinds = new(StringComparer.Ordinal)
    {
        ["notion"] = "Notion pages", ["slack"] = "Slack channels and messages", ["gmail"] = "Gmail messages", ["email"] = "email messages",
        ["github"] = "GitHub repositories", ["linear"] = "Linear issues", ["discord"] = "Discord channels and messages",
        ["gdrive"] = "Google Drive files", ["gdocs"] = "Google Docs documents", ["gsheets"] = "Google Sheets spreadsheets",
        ["gslides"] = "Google Slides presentations", ["gcal"] = "Google Calendar events", ["dropbox"] = "Dropbox files", ["box"] = "Box files",
        ["s3"] = "objects in an S3 bucket", ["postgres"] = "Postgres tables", ["mongodb"] = "MongoDB collections", ["airtable"] = "Airtable bases",
        ["trello"] = "Trello boards", ["ram"] = "files held in memory by Mirage", ["disk"] = "files on the Mirage server's disk",
    };

    private static string M(string key, params (string, object)[] values) => Fill(Messages[key], values);

    /// <summary>
    /// Gets the Mirage HTTP API versions this mount is tested with: <c>0.1</c>, served by <c>mirage-ai</c> 0.1.0.
    /// </summary>
    public static IReadOnlyList<string> SupportedVersions { get; } = ["0.1"];

    private readonly string _server, _workspace, _root;
    private readonly bool _allowUntested;
    private readonly SemaphoreSlim _connect = new(1, 1);
    private volatile bool _connected;
    private string _rootPrefix = "/"; // The Mirage mount the root is in, for its layout text.

    internal ConnectorApi Api { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="MirageSource"/> class for the folder <paramref name="options"/> names.
    /// </summary>
    /// <param name="token">
    /// Supplies the server's bearer token whenever a request needs one. The agent never sees it.
    /// </param>
    /// <param name="options">Which server, workspace and folder, and how to reach them.</param>
    /// <exception cref="ArgumentNullException"><paramref name="token"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The URL isn't an http(s) URL without credentials, query or fragment; it is plain http to a host other than loopback; it
    /// names a loopback host but no <see cref="MirageOptions.Transport"/> is given; or the workspace or root isn't valid.
    /// </exception>
    public MirageSource(Func<CancellationToken, ValueTask<string>> token, MirageOptions options)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(options);
        if (!Uri.TryCreate(options.ServerUrl, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")
            || u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0)
        {
            throw new ArgumentException("ServerUrl: an http or https URL without credentials, query or fragment", nameof(options));
        }

        bool loopback = u.IsLoopback || (IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
        if (u.Scheme == "http" && !loopback)
        {
            throw new ArgumentException("ServerUrl: plain http only to a loopback host; use https", nameof(options));
        }

        if (loopback && options.Transport is null)
        {
            throw new ArgumentException("ServerUrl: a server on this machine needs a Transport you supply (the default refuses loopback addresses)", nameof(options));
        }

        if (options.Workspace is null || !WorkspacePattern().IsMatch(options.Workspace))
        {
            throw new ArgumentException("Workspace: 1-128 letters, digits, '.', '_' or '-'", nameof(options));
        }

        var parts = (options.Root ?? "/").Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (options.Root?.StartsWith('/') != true || parts.Any(p => p is "." or ".." || p.Contains('\0') || p.Contains('\\')))
        {
            throw new ArgumentException("Root: an absolute path without . or .. parts", nameof(options));
        }

        this._server = u.GetLeftPart(UriPartial.Path).TrimEnd('/');
        this._workspace = options.Workspace;
        this._root = parts.Length == 0 ? "" : "/" + string.Join('/', parts);
        this._allowUntested = options.AllowUntestedVersion;
        this.Id = options.Id ?? this._workspace + (this._root.Length == 0 ? "/" : this._root);
        this.Api = new ConnectorApi("Mirage", token, options.Transport, options.Timeout, options.Rate);
    }

    /// <inheritdoc/>
    public string Type => "mirage";

    /// <inheritdoc/>
    public string Id { get; }

    /// <inheritdoc/>
    public MountCapabilities Capabilities => MountCapabilities.Write | MountCapabilities.Delete | MountCapabilities.Rename | MountCapabilities.Mkdir;

    /// <summary>
    /// Gets the server's API version once the source has connected, or <see langword="null"/> before.
    /// </summary>
    public string? ServerVersion { get; private set; }

    /// <summary>
    /// Gets what the folder holds, such as "Notion pages", once the source has connected: the Mirage mount's own
    /// description when it has one (untrusted, cleaned and cut), otherwise a phrase for its integration.
    /// </summary>
    /// <remarks>
    /// A mount of this source uses it as its description unless the host gives one (<see cref="MountOptions.Description"/>).
    /// </remarks>
    public string? Description { get; private set; }

    // ----- requests -----

    private string Url(string op) => $"{this._server}/v1/workspaces/{this._workspace}/{op}";

    private string Remote(string path) => path == "/" ? (this._root.Length == 0 ? "/" : this._root) : this._root + path;

    /// <summary>
    /// The error answer of a call: its status, code and errno, and Mirage's message (cut).
    /// </summary>
    private sealed class MirageError(int status, string code, string errno, string message) : Exception($"HTTP {status} {code} {errno}")
    {
        public int Status { get; } = status;
        public string Code { get; } = code;
        public string Errno { get; } = errno;
        public string Text { get; } = message;
    }

    private sealed class Missing(string message) : MountSourceException(message);

    private static MirageError ErrorOf(int status, byte[] raw)
    {
        JsonNode? answer = null;
        var ok = raw.Length is > 0 and <= MaxResponse && TryParse(Encoding.UTF8.GetString(raw), out answer);
        var (code, message) = ConnectorApi.ErrorFields(ok ? answer : null);
        var errno = Str(Obj(answer?["error"])?["errno"]) ?? "";
        return new MirageError(status, code, errno.Length > 32 ? "" : errno, message);
    }

    private async Task<JsonObject> CallAsync(string method, string url, JsonObject? body, CancellationToken ct, bool idempotent = false)
    {
        var data = body is null ? null : Encoding.UTF8.GetBytes(body.ToJsonString());
        List<KeyValuePair<string, string>> hs = [new("Accept", "application/json")];
        if (data is not null)
        {
            hs.Add(new("Content-Type", "application/json"));
        }

        var (status, _, raw) = await this.Api.SendAsync(method, url, data, hs, ct, idempotent: idempotent).ConfigureAwait(false);
        if (status >= 400)
        {
            throw ErrorOf(status, raw);
        }

        return this.Api.Answer(status, raw);
    }

    // stat, readdir and read change nothing, so they are retried like a GET although Mirage takes them as POST.
    private Task<JsonObject> VfsAsync(string op, JsonObject body, CancellationToken ct) =>
        this.CallAsync("POST", this.Url("vfs/" + op), body, ct, idempotent: op is "stat" or "readdir");

    private static Exception Refusal(string path, MirageError e)
    {
        if (e.Status == 401)
        {
            return new MountSourceException(M("token"));
        }

        if (e.Status == 403)
        {
            var reason = AgentVfsExtensions.Clean(e.Text.Length > 0 ? e.Text : e.Code, 200, cell: false);
            return new MountSourceException(M("denied", ("path", path), ("reason", reason.Length > 0 ? reason : "HTTP 403")));
        }

        if (e.Errno == "ENOENT")
        {
            return new Missing(M("missing", ("path", path)));
        }

        if (e.Status == 404)
        {
            return new MountSourceException(M("gone"));
        }

        if (e.Code == "stale_write")
        {
            return new MountConflictException(M("changed", ("path", path)));
        }

        if (e.Errno == "EEXIST" || e.Code == "already_exists")
        {
            return new MountConflictException(M("exists", ("path", path)));
        }

        if (e.Status == 413 || e.Errno == "EFBIG")
        {
            return new MountSourceException(M("tooLarge", ("path", path)));
        }

        if (s_errno.TryGetValue(e.Errno, out var text))
        {
            return new MountSourceException(M("errno", ("path", path), ("text", text)));
        }

        // Never Mirage's own message here: a server error may name the server's files.
        return e.Status >= 500
            ? new MountSourceException(M("failed", ("path", path), ("status", e.Status)))
            : new MountSourceException(M("refused", ("path", path), ("status", e.Status), ("code", AgentVfsExtensions.Clean(e.Code, 40, cell: false))));
    }

    private async Task<T> GuardAsync<T>(string path, CancellationToken ct, Func<Task<T>> run)
    {
        try
        {
            await this.ConnectAsync(ct).ConfigureAwait(false);
            return await run().ConfigureAwait(false);
        }
        catch (MirageError e) { throw Refusal(path, e); }
    }

    // ----- connecting -----

    /// <summary>
    /// Checks the server's API version, finds the Mirage mount that holds the root, and checks that the root is a folder.
    /// Done once; a failure is tried again on the next call.
    /// </summary>
    private async Task ConnectAsync(CancellationToken ct)
    {
        if (this._connected)
        {
            return;
        }

        await this._connect.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (this._connected)
            {
                return;
            }

            var info = Obj((await this.CallAsync("GET", this._server + "/openapi.json", null, ct).ConfigureAwait(false))["info"]);
            var title = Str(info?["title"]) ?? "";
            var version = Str(info?["version"]) ?? "";
            if (!this._allowUntested)
            {
                if (!title.StartsWith("Mirage", StringComparison.Ordinal))
                {
                    throw new MountSourceException(M("notMirage"));
                }

                if (!SupportedVersions.Contains(version))
                {
                    throw new MountSourceException(M("version", ("version", AgentVfsExtensions.Clean(version.Length > 0 ? version : "unknown", 40, cell: false)),
                        ("supported", string.Join(", ", SupportedVersions))));
                }
            }

            JsonObject ws;
            try { ws = await this.CallAsync("GET", this.Url("").TrimEnd('/'), null, ct).ConfigureAwait(false); }
            catch (MirageError e) when (e.Status == 404) { throw new MountSourceException(M("noWorkspace", ("workspace", this._workspace))); }
            var (prefix, vfs, description) = Holder(ws["mounts"] as JsonArray, this._root + "/");
            this._rootPrefix = prefix;
            var own = AgentVfsExtensions.Clean(description, MaxDescription, cell: false);
            this.Description = own.Length > 0 ? own
                : vfs.Length == 0 ? null
                : s_kinds.TryGetValue(vfs, out var kind) ? kind : AgentVfsExtensions.Clean(vfs, 40, cell: false) + " data";

            var root = await this.StatRemoteAsync(this.Remote("/"), ct).ConfigureAwait(false);
            if (root is not { IsDir: true })
            {
                throw new MountSourceException(M("rootNotDir", ("root", this.Remote("/"))));
            }

            this.ServerVersion = AgentVfsExtensions.Clean(version, 40, cell: false);
            this._connected = true;
        }
        catch (MirageError e) { throw Refusal("/", e); }
        finally { this._connect.Release(); }
    }

    /// <summary>
    /// Finds the Mirage mount with the longest prefix that holds <paramref name="path"/> (which ends in /).
    /// </summary>
    private static (string Prefix, string Vfs, string Description) Holder(JsonArray? mounts, string path)
    {
        var best = ("/", "", "");
        int bestLength = -1;
        foreach (var m in (mounts ?? []).Take(1000).OfType<JsonObject>())
        {
            var p = Str(m["prefix"]) ?? "";
            var withSlash = p.EndsWith('/') ? p : p + "/";
            if (p.StartsWith('/') && path.StartsWith(withSlash, StringComparison.Ordinal) && withSlash.Length > bestLength)
            {
                bestLength = withSlash.Length;
                best = (withSlash.Length > 1 ? withSlash.TrimEnd('/') : "/", Str(m["vfs"]) ?? "", Str(m["description"]) ?? "");
            }
        }

        return best;
    }

    // ----- entries -----

    /// <summary>
    /// Makes an entry from Mirage's file metadata, or <see langword="null"/> for a type the mount doesn't show (links are
    /// already followed; FIFOs, devices and sockets are left out).
    /// </summary>
    private static MountEntry? Entry(string name, JsonObject? e)
    {
        var type = Str(e?["type"]);
        if (e is null || type is not ("file" or "directory"))
        {
            return null;
        }

        long? size = IsNumber(e["size"]) && Num(e["size"]!) is var n && n >= 0 && n <= long.MaxValue / 2 ? (long)n : null;
        DateTime? modified = Str(e["modified"]) is { Length: <= 64 } t
            && DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        // Fingerprint alone isn't enough: disk gives the modification time to the millisecond.
        var version = string.Join("|", Text(e["fingerprint"]), Text(e["revision"]), Text(e["modified"]), Text(e["size"]));
        if (Text(e["fingerprint"]).Length + Text(e["revision"]).Length + Text(e["modified"]).Length == 0)
        {
            // Nothing that changes with the file: a version that never matches, so writes over it fail as conflicts.
            version = "unknown:" + Guid.NewGuid().ToString("N");
        }
        if (version.Length > 200)
        {
            version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version)));
        }

        // A folder's time changes with what it holds, which a delete of its files changes first; so a folder has one version.
        return type == "directory" ? new MountEntry(name, true, 0, modified, "directory") : new MountEntry(name, false, size, modified, version);
    }

    private static string Text(JsonNode? n) => n is null ? "" : Str(n) ?? n.ToJsonString();

    private async Task<MountEntry?> StatRemoteAsync(string remote, CancellationToken ct)
    {
        try
        {
            var got = await this.VfsAsync("stat", new JsonObject { ["path"] = remote }, ct).ConfigureAwait(false);
            return Entry(remote[(remote.LastIndexOf('/') + 1)..], Obj(got["entry"]));
        }
        catch (MirageError e) when (e.Errno == "ENOENT") { return null; }
    }

    /// <summary>
    /// Gets an entry and checks it is still at <paramref name="expected"/> (any version when that is <see langword="null"/>).
    /// </summary>
    private async Task<MountEntry> CheckedAsync(string path, string? expected, CancellationToken ct)
    {
        var e = await this.StatRemoteAsync(this.Remote(path), ct).ConfigureAwait(false) ?? throw new MountConflictException(M("deleted", ("path", path)));
        if (expected is not null && e.Version != expected)
        {
            throw new MountConflictException(M("changed", ("path", path)));
        }

        return e;
    }

    private async Task<string> VersionAsync(string path, CancellationToken ct) =>
        (await this.StatRemoteAsync(this.Remote(path), ct).ConfigureAwait(false))?.Version ?? "";

    // ----- the source -----

    /// <inheritdoc/>
    public Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken) => this.GuardAsync(path, cancellationToken, async () =>
    {
        var remote = this.Remote(path);
        var got = await this.VfsAsync("readdir", new JsonObject { ["path"] = remote }, cancellationToken).ConfigureAwait(false);
        var prefix = remote == "/" ? "/" : remote + "/";
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in (got["items"] as JsonArray ?? []).Select(Str))
        {
            if (names.Count >= Math.Max(0, maxEntries))
            {
                break;
            }

            // Only names directly in this folder: anything else the server sends is left out.
            if (item is not null && item.StartsWith(prefix, StringComparison.Ordinal) && item[prefix.Length..] is var name
                && MountManager.Valid(new MountEntry(name, false)) && seen.Add(name))
            {
                names.Add(name);
            }
        }

        var entries = new MountEntry?[names.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, names.Count),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = cancellationToken },
            async (i, ct) => entries[i] = (await this.StatRemoteAsync(prefix + names[i], ct).ConfigureAwait(false)) is { } e ? e with { Name = names[i] } : null).ConfigureAwait(false);
        return (IReadOnlyList<MountEntry>)[.. entries.OfType<MountEntry>()];
    });

    /// <inheritdoc/>
    public Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken) => this.GuardAsync(path, cancellationToken, async () =>
    {
        var e = await this.StatRemoteAsync(this.Remote(path), cancellationToken).ConfigureAwait(false);
        return e is null ? null : e with { Name = path[(path.LastIndexOf('/') + 1)..] };
    });

    /// <inheritdoc/>
    public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken) => this.GuardAsync(path, cancellationToken, async () =>
    {
        maxBytes = Math.Clamp(maxBytes, 0, MaxResponse);
        var body = new JsonObject { ["path"] = this.Remote(path), ["raw"] = true, ["stream"] = true, ["size"] = maxBytes + 1 };
        List<KeyValuePair<string, string>> hs = [new("Accept", "application/octet-stream, application/json"), new("Content-Type", "application/json")];
        var (status, rh, raw) = await this.Api.SendAsync("POST", this.Url("vfs/read"), Encoding.UTF8.GetBytes(body.ToJsonString()), hs, cancellationToken,
            limit: Math.Max(maxBytes / 3 * 4 + 1024, 64 * 1024), idempotent: true).ConfigureAwait(false);
        if (status >= 400)
        {
            throw ErrorOf(status, raw);
        }

        if (ConnectorApi.Header(rh, "Content-Type")?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            // A server that ignored "stream" answers {"data": base64}.
            try { raw = Convert.FromBase64String(Str(this.Api.Answer(status, raw)["data"]) ?? ""); }
            catch (FormatException) { throw new MountSourceException(M("failed", ("path", path), ("status", status))); }
        }

        return raw.Length > maxBytes ? throw new MountSourceException(M("tooLarge", ("path", path))) : raw;
    });

    /// <inheritdoc/>
    public Task<string> WriteAsync(string path, byte[] data, string? expectedVersion, CancellationToken cancellationToken) => this.GuardAsync(path, cancellationToken, async () =>
    {
        ArgumentNullException.ThrowIfNull(data);
        var ct = cancellationToken;
        if (expectedVersion is null)
        {
            if (await this.StatRemoteAsync(this.Remote(path), ct).ConfigureAwait(false) is not null)
            {
                throw new MountConflictException(M("exists", ("path", path)));
            }
        }
        else
        {
            await this.CheckedAsync(path, expectedVersion, ct).ConfigureAwait(false);
        }

        await this.VfsAsync("write", new JsonObject { ["path"] = this.Remote(path), ["data"] = Convert.ToBase64String(data) }, ct).ConfigureAwait(false);
        return await this.VersionAsync(path, ct).ConfigureAwait(false);
    });

    /// <inheritdoc/>
    public Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => this.GuardAsync(path, cancellationToken, async () =>
    {
        var e = await this.CheckedAsync(path, expectedVersion, cancellationToken).ConfigureAwait(false);
        await this.VfsAsync(e.IsDir ? "rmdir" : "unlink", new JsonObject { ["path"] = this.Remote(path) }, cancellationToken).ConfigureAwait(false);
        return true;
    });

    /// <inheritdoc/>
    public Task<string?> MkdirAsync(string path, CancellationToken cancellationToken) => this.GuardAsync(path, cancellationToken, async () =>
    {
        await this.VfsAsync("mkdir", new JsonObject { ["path"] = this.Remote(path) }, cancellationToken).ConfigureAwait(false);
        var v = await this.VersionAsync(path, cancellationToken).ConfigureAwait(false);
        return v.Length > 0 ? v : null;
    });

    /// <inheritdoc/>
    public Task<string?> RenameAsync(string path, string to, string? expectedVersion, CancellationToken cancellationToken) => this.GuardAsync(path, cancellationToken, async () =>
    {
        await this.CheckedAsync(path, expectedVersion, cancellationToken).ConfigureAwait(false);
        if (await this.StatRemoteAsync(this.Remote(to), cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new MountConflictException(M("exists", ("path", to))); // Mirage's rename replaces what is there.
        }

        await this.VfsAsync("rename", new JsonObject { ["src"] = this.Remote(path), ["dst"] = this.Remote(to) }, cancellationToken).ConfigureAwait(false);
        var v = await this.VersionAsync(to, cancellationToken).ConfigureAwait(false);
        return v.Length > 0 ? v : null;
    });

    // ----- layout -----

    /// <summary>
    /// Gets what Mirage's <c>VFS.md</c> says about the layout of the Mirage mount that holds the root, or
    /// <see langword="null"/> when it says nothing (plain files, such as S3 or ram, have no layout).
    /// </summary>
    /// <remarks>
    /// The text is the server's, untrusted and cut at 4,000 characters; its paths are Mirage's, not the mount's. Give it to
    /// <see cref="AgentVfsOptions.PathLayouts"/>, which fences and cleans it, rather than to the agent directly.
    /// </remarks>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The layout text, or <see langword="null"/>.</returns>
    public Task<string?> LayoutAsync(CancellationToken cancellationToken = default) => this.GuardAsync("/", cancellationToken, async () =>
    {
        var (status, _, raw) = await this.Api.SendAsync("GET", this.Url("vfs-md"), null, [new("Accept", "text/markdown, text/plain")], cancellationToken, limit: MaxDocument).ConfigureAwait(false);
        if (status >= 400)
        {
            throw ErrorOf(status, raw);
        }

        return raw.Length > MaxDocument ? null : LayoutSection(Encoding.UTF8.GetString(raw), this._rootPrefix);
    });

    /// <summary>
    /// Cuts the <c>### `prefix`</c> part of the <c>## VFS Layout</c> section out of a VFS.md.
    /// </summary>
    internal static string? LayoutSection(string document, string prefix)
    {
        var lines = document.Replace("\r\n", "\n").Split('\n');
        int start = Array.FindIndex(lines, l => l.TrimEnd() == "## VFS Layout");
        if (start < 0)
        {
            return null;
        }

        var heading = "### `" + prefix + "`";
        int at = Array.FindIndex(lines, start + 1, l => l.TrimEnd() == heading || l.StartsWith("## ", StringComparison.Ordinal));
        if (at < 0 || lines[at].StartsWith("## ", StringComparison.Ordinal))
        {
            return null;
        }

        var body = lines.Skip(at + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal) && !l.StartsWith("### ", StringComparison.Ordinal));
        var text = string.Join('\n', body).Trim();
        return text.Length == 0 ? null : text.Length > MaxLayout ? text[..MaxLayout] : text;
    }
}

/// <summary>
/// A source that says what it holds, for the mount's description when the host gives none.
/// </summary>
internal interface IDescribedSource
{
    string? Description { get; }
}

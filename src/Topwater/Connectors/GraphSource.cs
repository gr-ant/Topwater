// Copyright (c) Grant Miller. Licensed under the MIT License.

// OneDrive and SharePoint through Microsoft Graph, as a mount source (docs/connectors/graph.md; the design is in
// docs/connectors/graph-design.md). A drive (a OneDrive, or one document library) shows its folders and files, with Office
// documents as their real bytes. A site is a folder of its document libraries, lists and subsites, by name; when two of them
// share a name, the list gets " (list)" and the subsite " (site)". A list is a folder of items, each a `Title.md` file that
// holds the item's columns as front matter. The token never reaches the agent and is never sent anywhere but the Graph API.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static Topwater.Connectors.ConnectorCommon;
using Headers = System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>;

namespace Topwater.Connectors;

/// <summary>
/// Says what a <see cref="GraphSource"/> mounts and how it reaches Microsoft Graph.
/// </summary>
/// <remarks>
/// Give exactly one of <see cref="Site"/> and <see cref="Drive"/>.
/// </remarks>
[System.Diagnostics.CodeAnalysis.Experimental("TW001")]
public sealed class GraphOptions
{
    /// <summary>
    /// Gets the SharePoint site to mount: its web URL (https://contoso.sharepoint.com/sites/Team), "host:/sites/Team", or its
    /// Graph id.
    /// </summary>
    public string? Site { get; init; }
    /// <summary>
    /// Gets the one drive to mount: a drive id, or "me" for the signed-in user's OneDrive.
    /// </summary>
    public string? Drive { get; init; }
    /// <summary>
    /// Gets your name for the mount in snapshots. It defaults to <see cref="Site"/> or <see cref="Drive"/>, and must never be
    /// a secret.
    /// </summary>
    public string? Id { get; init; }
    /// <summary>
    /// Gets the handler that sends the requests (tests pass a fake).
    /// </summary>
    /// <remarks>
    /// The default is the network, never following redirects and refusing internal addresses, like the shell's web access. A
    /// handler that follows redirects is refused.
    /// </remarks>
    public HttpMessageHandler? Transport { get; init; }
    /// <summary>
    /// Gets the time limit of one request.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>
    /// Gets the Graph endpoint, which must be https.
    /// </summary>
    public string ApiUrl { get; init; } = GraphSource.Graph;
    /// <summary>
    /// Gets the most requests a second, or <see langword="null"/> for no spacing.
    /// </summary>
    public double? Rate { get; init; }
    /// <summary>
    /// Gets the Topwater label of each Microsoft Purview sensitivity label, by the label's id (a GUID), or
    /// <see langword="null"/> (the default) to look up no labels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When it is set and the shell tracks labels, the first read of a Word, Excel, PowerPoint or PDF file in a library asks
    /// Graph for the file's sensitivity labels (<c>extractSensitivityLabels</c>) and gives the file the mapped label joined
    /// with the mount's. A file with no sensitivity label keeps the mount's label. A label id missing from the map, a failed,
    /// refused (423), malformed or slow answer gives the file <see cref="LabelOptions.DefaultLabel"/> (private by default).
    /// </para>
    /// <para>
    /// The answer is kept per file version. See docs/connectors/graph.md.
    /// </para>
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("TW015")]
    public IReadOnlyDictionary<string, DataLabel>? SensitivityLabels { get; init; }
}

/// <summary>
/// A mount source for a OneDrive or SharePoint document library, or a SharePoint site with its libraries, lists and subsites
/// (docs/connectors/graph.md).
/// </summary>
/// <remarks>
/// The <c>token</c> callback returns a current access token for Microsoft Graph and is asked before every request; signing
/// in is the host's job.
/// </remarks>
/// <example>
/// <code>
/// await shell.MountAsync("/mnt/sp", new GraphSource(GetTokenAsync, new() { Site = "https://contoso.sharepoint.com/sites/Team" }), MountMode.Staged);
/// </code>
/// </example>
[System.Diagnostics.CodeAnalysis.Experimental("TW001")]
public sealed partial class GraphSource : IMountSource, ILabeledSource
{
    /// <summary>
    /// The Microsoft Graph v1.0 endpoint, which is the default <see cref="GraphOptions.ApiUrl"/>.
    /// </summary>
    public const string Graph = "https://graph.microsoft.com/v1.0";
    internal const int SimpleUpload = 4 * 1024 * 1024; // The bytes a single PUT may send; more goes through an upload session.
    internal const int Chunk = 10 * 320 * 1024; // An upload session's chunk, which must be a multiple of 320 KiB.
    internal const int Page = 200; // The entries asked for per page.
    internal const int MaxListRequests = 50; // The pages one listing may take.
    internal static int MaxSiteDepth = 8; // How many levels of subsites below the mounted site are shown (tests lower it).
    internal const int MaxPath = 400; // The characters in a decoded SharePoint path, the library's own path included.
    internal const long MaxCopyBytes = 250_000_000; // The bytes a move between libraries may copy.
    internal const int MaxCopyEntries = 1000;
    internal const int MaxItemBytes = 1_000_000; // The size of a list item file.
    internal const int MaxVersion = MountManager.MaxVersion; // A version longer than mounts keep is cut to it.
    private const string Select = "id,name,size,eTag,cTag,lastModifiedDateTime,folder,file";
    internal const int MaxLabelResponse = 64 * 1024; // The bytes of a sensitivity label answer; a few labels take a few hundred.
    internal const int MaxLabelCache = 10_000;
    // The extensions SharePoint extracts sensitivity labels from (Microsoft Learn, "Enable sensitivity labels for files in
    // SharePoint and OneDrive", checked 2026-11-30): Word, Excel and PowerPoint, and PDF.
    private static readonly HashSet<string> s_labelled = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".dotm",
        ".xls", ".xlt", ".xla", ".xlc", ".xlm", ".xlw", ".xlsx", ".xltx", ".xlsm", ".xltm", ".xlam", ".xlsb",
        ".ppt", ".pot", ".pps", ".ppa", ".pptx", ".ppsx", ".ppsxm", ".potx", ".ppam", ".pptm", ".potm", ".ppsm",
        ".pdf",
    };

    [GeneratedRegex("^[A-Za-z0-9!_.,:-]{1,400}$")]
    private static partial Regex IdPattern();
    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}(T[0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?(Z|[+-][0-9]{2}:[0-9]{2})?)?$")]
    private static partial Regex DatePattern();

    private const string Illegal = "\"*:<>?/\\|";
    private static readonly HashSet<string> s_reserved = ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" }), ".LOCK", "DESKTOP.INI"];
    // The columns every list has that say nothing about the item, or that the file name already shows (Title).
    private static readonly HashSet<string> s_skip = ["Title", "ContentType", "Attachments", "Edit", "LinkTitle", "LinkTitleNoMenu", "DocIcon", "ItemChildCount",
        "FolderChildCount", "AppAuthor", "AppEditor", "ComplianceAssetId"];
    private static readonly HashSet<string> s_setBySharePoint = ["ID", "Created", "Modified", "Author", "Editor"];
    private static readonly string[] s_types = ["text", "choice", "number", "currency", "boolean", "dateTime", "personOrGroup", "lookup", "calculated",
        "hyperlinkOrPicture", "term", "geolocation", "thumbnail", "contentApprovalStatus"];
    private static readonly HashSet<string> s_editableTypes = ["text", "choice", "number", "currency", "boolean", "dateTime"];

    // What the agent sees (the framework puts "mount: <machine path>: " before an apply failure).
    internal static readonly Dictionary<string, string> Messages = new()
    {
        ["token"] = "Microsoft Graph refused the token (HTTP 401)",
        ["denied"] = "{path}: access denied (the app or the signed-in user lacks permission)",
        ["missing"] = "{path}: No such file or directory",
        ["goneSinceListed"] = "{path}: No such file or directory (deleted in SharePoint since it was listed)",
        ["changed"] = "{path}: changed in SharePoint since it was read",
        ["changedCode"] = "{path}: changed in SharePoint since it was read ({code})",
        ["deleted"] = "{path}: deleted in SharePoint since it was read",
        ["exists"] = "{path}: already exists",
        ["locked"] = "{path}: locked in SharePoint (checked out or open for editing)",
        ["full"] = "{path}: the library is out of storage",
        ["refused"] = "{path}: SharePoint refused the change: {reason}",
        ["cantOpen"] = "the {what} can't be opened: {reason}",
        ["nextPage"] = "Microsoft Graph sent a next page on another host; not followed",
        ["notJson"] = "Microsoft Graph sent a response that isn't a JSON object (HTTP {status})",
        ["badId"] = "Microsoft Graph sent an id that can't be used",
        ["badName"] = "{path}: SharePoint doesn't allow this name (no \" * : < > ? \\ |, leading or trailing spaces, trailing dot, "
                      + "reserved names such as CON or .lock, _vti_, or ~$ at the start)",
        ["tooLong"] = "{path}: the path is too long for SharePoint (over {max} characters with the library's own path)",
        ["notDir"] = "{path}: Not a directory",
        ["isDir"] = "{path}: Is a directory",
        ["tooLarge"] = "{path}: File too large",
        ["downloadNotHttps"] = "{path}: the download link isn't https",
        ["downloadFailed"] = "{path}: the download failed (HTTP {status})",
        ["noUploadLink"] = "{path}: Microsoft Graph sent no usable upload link",
        ["uploadEnded"] = "{path}: the upload ended without the file being saved",
        ["filesInLibrary"] = "{path}: a site holds libraries, lists and subsites; put files in a library",
        ["noCreateContainer"] = "{path}: new libraries, lists and sites aren't created from here; create them in SharePoint",
        ["noRenameContainer"] = "{path}: libraries, lists and sites aren't renamed or moved from here; do it in SharePoint",
        ["noDeleteContainer"] = "{path}: libraries, lists and sites aren't deleted from here; do it in SharePoint",
        ["notEmpty"] = "{path}: the folder isn't empty in SharePoint (someone added to it); not deleted",
        ["noTargetFolder"] = "{path}: the folder it moves to doesn't exist",
        ["fileToLibrary"] = "{path}: files and folders can only move to a library",
        ["itemToList"] = "{path}: a list item can only move to a list",
        ["itemsAreMd"] = "{path}: a list holds items, one .md file each",
        ["noFolderInList"] = "{path}: a list holds items, not folders",
        ["itemTooLarge"] = "{path}: too large for a list item (over {max} bytes)",
        ["itemUtf8"] = "{path}: a list item is UTF-8 text",
        ["itemText"] = "{path}: a list item holds only its columns, as front matter between --- lines",
        ["noColumn"] = "{path}: no column {name} in this list",
        ["readOnlyColumn"] = "{path}: {name} can't be changed ({why})",
        ["notEditable"] = "{path}: {name} can't be changed here",
        ["expected"] = "{path}: {name}: expected {what}",
        ["copyTooMany"] = "{path}: too many entries to move between libraries (over {max}); move it in SharePoint",
        ["copyTooLarge"] = "{path}: too large to move between libraries (over {max} bytes); move it in SharePoint",
        ["copiedNotDeleted"] = "{path}: copied to {to}, but the original could not be deleted: {reason}",
        // Not an error: what Note(change) tells the host about a move between libraries, lists or sites.
        ["crossMove"] = "copy + delete: {path} moves to another library, list or site; the copy gets a new id and loses version "
                        + "history and sharing",
    };
    // The {why} of "readOnlyColumn".
    internal static readonly Dictionary<string, string> ReadOnly = new() { ["sharepoint"] = "set by SharePoint", ["type"] = "a {type} column, not editable here" };
    // The {what} of "expected" for each column type.
    internal static readonly Dictionary<string, string> Expected = new()
    {
        ["text"] = "text",
        ["maxLength"] = "at most {max} characters",
        ["choiceName"] = "a choice's name",
        ["choice"] = "one of {choices}",
        ["number"] = "a number",
        ["boolean"] = "true or false",
        ["dateTime"] = "a date (\"2026-12-10\") or a date and time (\"2026-12-10T09:00:00Z\")",
    };

    private static string M(string key, params (string, object)[] values) => Fill(Messages[key], values);

    /// <summary>
    /// The error for a path that names nothing.
    /// </summary>
    private sealed class Missing(string message) : MountSourceException(message);

    /// <summary>
    /// A name at a site's level: a library (drive), a list or a subsite.
    /// </summary>
    private sealed record Container(string Kind, string Id, string Prefix = "");

    private sealed record SiteNames(List<KeyValuePair<string, Container>> Order, Dictionary<string, Container> ByName);

    /// <summary>
    /// What a path names. Kind is site, drive (a path in a library), list (the list's folder), item (a list item file) or
    /// new-in-site. Top is the mount path of the library, list or site the path is in, which tells whether a move crosses one.
    /// </summary>
    private sealed record Loc(string Kind, string Top, string Site = "", string Drive = "", string List = "", string Rel = "/", string Prefix = "");

    /// <summary>
    /// A list column. Key is its name in the front matter (the display name, or the internal name when two columns share one).
    /// Name is the key in an item's fields. ReadOnly says why it can't be changed here, or is "" when it can.
    /// </summary>
    private sealed record Column(string Key, string Name, string Type, string ReadOnly, string[] Choices, bool FreeChoice, long? MaxLength);

    private sealed class ListData
    {
        public volatile List<Column> Columns = [];
        public volatile Dictionary<string, string> Names = new(StringComparer.Ordinal); // File name to item id, as last listed; replaced, never changed.

        public void Change(Action<Dictionary<string, string>> change)
        {
            lock (this) { var n = new Dictionary<string, string>(this.Names, StringComparer.Ordinal); change(n); this.Names = n; }
        }
    }

    private readonly string? _siteRef, _driveRef;
    private readonly string _apiUrl;
    private Loc? _root;
    private readonly ConcurrentDictionary<string, SiteNames> _containers = new(StringComparer.Ordinal); // A site's mount path to its names.
    private readonly ConcurrentDictionary<string, ListData> _lists = new(StringComparer.Ordinal); // A list id to its columns and item names.
    private readonly Dictionary<Guid, DataLabel>? _labels; // The host's sensitivity label map, by id.
    private readonly ConcurrentDictionary<string, DataLabel> _labelCache = new(StringComparer.Ordinal); // "path\ncontent hash" to the file's label.

    /// <summary>
    /// The time one sensitivity label lookup may take before the file is private. Tests lower it.
    /// </summary>
    internal TimeSpan LabelTimeout = TimeSpan.FromSeconds(10);

    internal ConnectorApi Api { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="GraphSource"/> class for the site or drive that <paramref name="options"/> names.
    /// </summary>
    /// <param name="token">
    /// Supplies a Graph access token whenever a request needs one. The agent never sees the token.
    /// </param>
    /// <param name="options">What to mount and how to reach Microsoft Graph.</param>
    /// <exception cref="ArgumentNullException"><paramref name="token"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> gives both or neither of <see cref="GraphOptions.Site"/> and <see cref="GraphOptions.Drive"/>,
    /// or its <see cref="GraphOptions.ApiUrl"/> is not an https URL.
    /// </exception>
    public GraphSource(Func<CancellationToken, ValueTask<string>> token, GraphOptions options)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(options);
        if ((options.Site is null) == (options.Drive is null))
        {
            throw new ArgumentException("give one of Site and Drive", nameof(options));
        }

        if (!options.ApiUrl.StartsWith("https://", StringComparison.Ordinal) || !Uri.TryCreate(options.ApiUrl, UriKind.Absolute, out _))
        {
            throw new ArgumentException("ApiUrl: an https URL", nameof(options));
        }

        this._siteRef = options.Site;
        this._driveRef = options.Drive;
        this.Id = options.Id ?? options.Site ?? options.Drive ?? "";
        this._apiUrl = options.ApiUrl.TrimEnd('/');
        this.Api = new ConnectorApi("Microsoft Graph", token, options.Transport, options.Timeout, options.Rate);
        if (options.SensitivityLabels is { } map)
        {
            this._labels = [];
            foreach (var (id, label) in map)
            {
                if (!Guid.TryParse(id, out var g))
                {
                    throw new ArgumentException($"SensitivityLabels: {id}: a sensitivity label id is a GUID", nameof(options));
                }

                this._labels[g] = label;
            }
        }
    }

    /// <inheritdoc/>
    public string Type => "graph";
    /// <inheritdoc/>
    public string Id { get; }
    /// <inheritdoc/>
    public MountCapabilities Capabilities => MountCapabilities.Write | MountCapabilities.Delete | MountCapabilities.Rename | MountCapabilities.Mkdir;

    // ----- requests -----

    private static Headers H(params (string, string)[] hs) => [.. hs.Select(h => KeyValuePair.Create(h.Item1, h.Item2))];
    private static Headers? IfMatch(string? version) => string.IsNullOrEmpty(version) ? null : H(("If-Match", version));

    private Task<JsonObject> CallAsync(string method, string url, JsonObject? body, Headers? headers, CancellationToken ct) =>
        this.Api.JsonAsync(method, url.StartsWith("https://", StringComparison.Ordinal) ? url : this._apiUrl + url, body, headers, ct);

    /// <summary>
    /// Sends a GET, returning <see langword="null"/> for a 404.
    /// </summary>
    private async Task<JsonObject?> GetAsync(string url, CancellationToken ct)
    {
        try { return await this.CallAsync("GET", url, null, null, ct).ConfigureAwait(false); }
        catch (ApiError e) when (e.Status == 404) { return null; }
    }

    /// <summary>
    /// Collects the <c>value</c> of every page, up to <paramref name="max"/> entries, following @odata.nextLink only back to
    /// the same API.
    /// </summary>
    private async Task<List<JsonObject>> PagesAsync(string url, int max, CancellationToken ct)
    {
        var output = new List<JsonObject>();
        url = $"{this._apiUrl}{url}{(url.Contains('?') ? '&' : '?')}$top={Math.Max(1, Math.Min(Page, max))}";
        for (int i = 0; i < MaxListRequests; i++)
        {
            var got = await this.CallAsync("GET", url, null, null, ct).ConfigureAwait(false);
            if (got["value"] is JsonArray rows)
            {
                output.AddRange(rows.OfType<JsonObject>());
            }

            var next = Str(got["@odata.nextLink"]);
            if (output.Count >= max || next is null || next == url)
            {
                break;
            }

            if (!next.StartsWith(this._apiUrl + "/", StringComparison.Ordinal))
            {
                throw new MountSourceException(M("nextPage"));
            }

            url = next;
        }
        return output.Count > max ? output[..max] : output;
    }

    private static Exception Refusal(string path, ApiError e) => e.Status switch
    {
        401 => new MountSourceException(M("token")),
        403 => new MountSourceException(M("denied", ("path", path))),
        404 => new Missing(M("missing", ("path", path))),
        409 or 412 => new MountConflictException(M("changedCode", ("path", path), ("code", e.Code.Length > 0 ? e.Code : e.Status.ToString(CultureInfo.InvariantCulture)))),
        423 => new MountSourceException(M("locked", ("path", path))),
        507 => new MountSourceException(M("full", ("path", path))),
        _ => new MountSourceException(M("refused", ("path", path), ("reason", e.Text.Length > 0 ? e.Text : e.Code.Length > 0 ? e.Code : e.Status.ToString(CultureInfo.InvariantCulture)))),
    };

    /// <summary>
    /// Runs an operation. An error answer that nothing more specific caught becomes the agent's message for the path.
    /// </summary>
    private static async Task<T> GuardAsync<T>(string path, Func<Task<T>> run)
    {
        try { return await run().ConfigureAwait(false); }
        catch (ApiError e) { throw Refusal(path, e); }
    }

    // ----- where a path leads -----

    private async Task<Loc> StartAsync(CancellationToken ct)
    {
        if (this._root is { } r)
        {
            return r;
        }

        try
        {
            if (this._driveRef is not null)
            {
                var d = await this.CallAsync("GET", (this._driveRef == "me" ? "/me/drive" : $"/drives/{SafeId(this._driveRef)}") + "?$select=id,webUrl", null, null, ct).ConfigureAwait(false);
                this._root = new Loc("drive", "/", Drive: SafeId(Str(d["id"])), Prefix: WebPath(Str(d["webUrl"])));
            }
            else
            {
                var s = await this.CallAsync("GET", SiteUrl(this._siteRef!) + "?$select=id,webUrl", null, null, ct).ConfigureAwait(false);
                this._root = new Loc("site", "/", Site: SafeId(Str(s["id"])));
            }
        }
        catch (ApiError e)
        {
            throw new MountSourceException(M("cantOpen", ("what", this._driveRef is not null ? "drive" : "site"), ("reason", Refusal("/", e).Message)));
        }
        return this._root;
    }

    private static string Sortable(JsonNode? n) => Str(n) ?? n?.ToJsonString() ?? "None";

    /// <summary>
    /// Gets a site's libraries, lists and subsites by name. Libraries keep their name; on a clash a list gets " (list)" and a
    /// subsite " (site)", and a name that is still taken gets " (2)".
    /// </summary>
    private async Task<SiteNames> SiteNamesAsync(string sitePath, string siteId, int depth, bool fresh, CancellationToken ct)
    {
        if (!fresh && this._containers.TryGetValue(sitePath, out var known))
        {
            return known;
        }

        var drives = await this.PagesAsync($"/sites/{siteId}/drives?$select=id,name,webUrl", 2000, ct).ConfigureAwait(false);
        var lists = await this.PagesAsync($"/sites/{siteId}/lists?$select=id,displayName,list", 2000, ct).ConfigureAwait(false);
        var subs = depth < MaxSiteDepth ? await this.PagesAsync($"/sites/{siteId}/sites?$select=id,displayName,name", 2000, ct).ConfigureAwait(false) : [];
        var found = new List<(string Name, Container C)>();
        foreach (var d in drives.OrderBy(d => Sortable(d["name"]), StringComparer.Ordinal))
        {
            if (Str(d["id"]) is { } id && OkId(id))
            {
                found.Add((SafeName(Str(d["name"]), "Library"), new Container("drive", id, WebPath(Str(d["webUrl"])))));
            }
        }

        var taken = found.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (kind, rows, tag) in new[] { ("list", lists, " (list)"), ("site", subs, " (site)") })
        {
            foreach (var row in rows.OrderBy(x => Sortable(x["displayName"]), StringComparer.Ordinal))
            {
                if (Str(row["id"]) is not { } id || !OkId(id))
                {
                    continue;
                }

                if (kind == "list")
                {
                    if (row["list"] is not JsonObject info)
                    {
                        continue;
                    }

                    var template = (Str(info["template"]) ?? "").ToLowerInvariant();
                    if (Truthy(info["hidden"]) || template.Contains("library") || template.Contains("catalog"))
                    {
                        continue; // Libraries are drives; hidden and system lists are left out.
                    }
                }
                var title = Str(row["displayName"]);
                var n = SafeName(string.IsNullOrEmpty(title) ? Str(row["name"]) : title, kind == "list" ? "List" : "Site");
                found.Add((taken.Contains(n) ? n + tag : n, new Container(kind, id)));
                taken.Add(n);
            }
        }

        var names = Unique(found.Select(f => f.Name));
        var order = names.Zip(found, (n, f) => KeyValuePair.Create(n, f.C)).ToList();
        var result = new SiteNames(order, order.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal));
        this._containers[sitePath] = result;
        return result;
    }

    private static bool Truthy(JsonNode? n) => Kind(n) switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => Str(n)!.Length > 0,
        JsonValueKind.Number => Num(n!) != 0,
        JsonValueKind.Array or JsonValueKind.Object => true,
        _ => false,
    };

    private async Task<Loc> WhereAsync(string path, CancellationToken ct)
    {
        var root = await this.StartAsync(ct).ConfigureAwait(false);
        if (root.Kind == "drive")
        {
            return root with { Rel = path };
        }

        var parts = path == "/" ? [] : path.Split('/')[1..];
        string sitePath = "/", site = root.Site;
        int depth = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            var names = await this.SiteNamesAsync(sitePath, site, depth, false, ct).ConfigureAwait(false);
            if (!names.ByName.TryGetValue(parts[i], out var c))
            {
                names = await this.SiteNamesAsync(sitePath, site, depth, true, ct).ConfigureAwait(false);
                if (!names.ByName.TryGetValue(parts[i], out c))
                {
                    throw new Missing(M("missing", ("path", path)));
                }
            }
            var here = "/" + string.Join('/', parts[..(i + 1)]);
            if (c.Kind == "site")
            {
                (sitePath, site, depth) = (here, c.Id, depth + 1);
                continue;
            }
            var rest = parts[(i + 1)..];
            if (c.Kind == "drive")
            {
                return new Loc("drive", here, Site: site, Drive: c.Id, Rel: "/" + string.Join('/', rest), Prefix: c.Prefix);
            }

            if (rest.Length > 1)
            {
                throw new Missing(M("missing", ("path", path)));
            }

            return new Loc(rest.Length > 0 ? "item" : "list", here, Site: site, List: c.Id, Rel: rest.Length > 0 ? rest[0] : "/");
        }
        return new Loc("site", sitePath, Site: site);
    }

    /// <summary>
    /// Finds the library, list or site a path is in, from what was listed, without a request.
    /// </summary>
    /// <returns>Its mount path, or <see langword="null"/> when it is not known.</returns>
    private string? TopOf(string path)
    {
        if (this._root is null || this._root.Kind == "drive")
        {
            return "/";
        }

        var parts = path.Split('/')[1..];
        var sitePath = "/";
        for (int i = 0; i < parts.Length; i++)
        {
            if (!this._containers.TryGetValue(sitePath, out var names) || !names.ByName.TryGetValue(parts[i], out var c))
            {
                return null;
            }

            var here = "/" + string.Join('/', parts[..(i + 1)]);
            if (c.Kind != "site")
            {
                return here;
            }

            sitePath = here;
        }
        return sitePath;
    }

    /// <summary>
    /// Says what the host should know about a change before applying it.
    /// </summary>
    /// <remarks>
    /// A rename between two libraries, lists or sites is a copy and a delete: the copy gets a new id, without the original's
    /// version history, sharing or metadata. This needs only what was listed, never a request.
    /// </remarks>
    /// <param name="change">The pending change.</param>
    /// <returns>A note for a move between libraries, lists or sites; otherwise <see langword="null"/>.</returns>
    public string? Note(MountChange change)
    {
        if (change.Kind != MountChangeKind.Rename || change.To is null)
        {
            return null;
        }

        var (a, b) = (this.TopOf(change.Path), this.TopOf(change.To));
        return a is null || b is null || a == b ? null : M("crossMove", ("path", change.Path));
    }

    // ----- drive requests -----

    /// <summary>
    /// Builds the URL of a path in a drive, addressed by path (/drives/D/root or /drives/D/root:/a/b:), plus a tail.
    /// </summary>
    private static string Dp(Loc loc, string? rel = null, string tail = "")
    {
        rel ??= loc.Rel;
        return rel == "/" ? $"/drives/{loc.Drive}/root{tail}" : $"/drives/{loc.Drive}/root:{Quote(rel)}:{tail}";
    }

    private async Task<JsonObject?> ItemAsync(Loc loc, string path, CancellationToken ct, string? rel = null)
    {
        JsonObject? got;
        try { got = await this.GetAsync(Dp(loc, rel) + $"?$select={Select}", ct).ConfigureAwait(false); }
        catch (ApiError e) { throw Refusal(path, e); }
        rel ??= loc.Rel;
        if (got is null || (rel != "/" && Str(got["name"]) != rel[(rel.LastIndexOf('/') + 1)..]))
        {
            return null; // SharePoint matches names without regard to case, but here another case is another name.
        }

        return got;
    }

    private static void CheckName(string path, Loc loc, string rel)
    {
        var name = rel[(rel.LastIndexOf('/') + 1)..];
        if (name.Any(c => Illegal.Contains(c)) || name != name.Trim(' ') || name.EndsWith('.') || s_reserved.Contains(name.ToUpperInvariant())
            || name.Contains("_vti_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("~$", StringComparison.Ordinal)
            || (rel.Count(c => c == '/') == 1 && name.Equals("forms", StringComparison.OrdinalIgnoreCase)))
        {
            throw new MountSourceException(M("badName", ("path", path)));
        }

        if (loc.Prefix.Length + rel.Length > MaxPath)
        {
            throw new MountSourceException(M("tooLong", ("path", path), ("max", MaxPath)));
        }
    }

    // ----- list requests -----

    private async Task<ListData> ColumnsAsync(Loc loc, bool fresh, CancellationToken ct)
    {
        var data = this._lists.GetOrAdd(loc.List, _ => new ListData());
        if (data.Columns.Count > 0 && !fresh)
        {
            return data;
        }

        var rows = await this.PagesAsync($"/sites/{loc.Site}/lists/{loc.List}/columns", 2000, ct).ConfigureAwait(false);
        var cols = new List<Column>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in rows)
        {
            if (Str(c["name"]) is not { } name || Truthy(c["hidden"]) || s_skip.Contains(name) || name.StartsWith('_'))
            {
                continue;
            }

            var t = s_types.FirstOrDefault(x => c[x] is JsonObject) ?? "other";
            var display = Str(c["displayName"]);
            var key = SafeName(string.IsNullOrEmpty(display) ? name : display, name);
            if (keys.Contains(key))
            {
                key = name;
            }

            keys.Add(key);
            var why = s_setBySharePoint.Contains(name) || Truthy(c["readOnly"]) ? ReadOnly["sharepoint"] : s_editableTypes.Contains(t) ? "" : Fill(ReadOnly["type"], ("type", t));
            var ch = c["choice"] as JsonObject;
            var choices = ch?["choices"] is JsonArray a ? a.Select(Str).OfType<string>().ToArray() : [];
            long? maxLength = t == "text" ? Int(c["text"]?["maxLength"]) : null;
            cols.Add(new Column(key, name, t, why, choices, Truthy(ch?["allowTextEntry"]), maxLength));
        }
        data.Columns = cols;
        return data;
    }

    private static (int, string) NumericKey(string id)
    {
        if (id.Length == 0 || !id.All(char.IsAsciiDigit))
        {
            return (0, "");
        }

        var t = id.TrimStart('0');
        return (t.Length, t);
    }

    private async Task<List<(string Name, JsonObject Item)>> ListItemsAsync(Loc loc, int max, CancellationToken ct)
    {
        var data = await this.ColumnsAsync(loc, true, ct).ConfigureAwait(false);
        var items = (await this.PagesAsync($"/sites/{loc.Site}/lists/{loc.List}/items?expand=fields", max, ct).ConfigureAwait(false))
            .Where(it => Str(it["id"]) is { } id && OkId(id) && it["fields"] is JsonObject && Str((it["contentType"] as JsonObject)?["name"]) != "Folder")
            .OrderBy(it => NumericKey(Str(it["id"])!)).ToList();
        var names = Unique(items.Select(it => SafeName(Str(it["fields"]!["Title"]), $"Item {Str(it["id"])}") + ".md"));
        data.Change(n => { n.Clear(); foreach (var (name, it) in names.Zip(items)) { n[name] = Str(it["id"])!; } });
        return [.. names.Zip(items)];
    }

    private async Task<JsonObject?> ItemOfAsync(Loc loc, string path, CancellationToken ct)
    {
        if (!this._lists.TryGetValue(loc.List, out var data) || !data.Names.ContainsKey(loc.Rel))
        {
            await this.ListItemsAsync(loc, 5000, ct).ConfigureAwait(false);
            data = this._lists[loc.List];
        }
        if (!data.Names.TryGetValue(loc.Rel, out var iid))
        {
            return null;
        }

        try { return await this.GetAsync($"/sites/{loc.Site}/lists/{loc.List}/items/{iid}?expand=fields", ct).ConfigureAwait(false); }
        catch (ApiError e) { throw Refusal(path, e); }
    }

    private static byte[] Render(ListData data, JsonObject item)
    {
        var f = item["fields"] as JsonObject ?? [];
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var c in data.Columns)
        {
            JsonNode? v;
            if (c.Name is "Author" or "Editor")
            {
                v = Copy(((item[c.Name == "Author" ? "createdBy" : "lastModifiedBy"] as JsonObject)?["user"] as JsonObject)?["displayName"]);
            }
            else if (c.Name == "ID") // Not among an item's fields: it is the item's id.
            {
                v = Str(item["id"]) is { } id && id.Length is > 0 and < 19 && id.All(char.IsAsciiDigit) ? JsonValue.Create(long.Parse(id, CultureInfo.InvariantCulture)) : null;
            }
            else if (c.Type is "personOrGroup" or "lookup")
            {
                v = Copy(f.TryGetPropertyValue(c.Name + "LookupId", out var lk) ? lk : f[c.Name]);
            }
            else
            {
                v = Copy(f[c.Name]);
            }

            values[c.Key] = v is JsonObject ? null : v;
        }
        var ro = data.Columns.Where(c => c.ReadOnly.Length > 0).Select(c => c.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        return Encoding.UTF8.GetBytes(FrontMatter(values, ro.Count > 0 ? "read-only: " + string.Join(", ", ro) : null));
    }

    /// <summary>
    /// Gets the fields to send for an item file: those whose value differs from the current file's.
    /// </summary>
    private static JsonObject Fields(string path, ListData data, string text, byte[]? current)
    {
        var (fm, body) = SplitFrontMatter(path, text);
        if (body.Trim().Length > 0)
        {
            throw new MountSourceException(M("itemText", ("path", path)));
        }

        var now = current is null ? null : SplitFrontMatter(path, Encoding.UTF8.GetString(current)).Values;
        var byKey = data.Columns.ToDictionary(c => c.Key, StringComparer.Ordinal);
        var output = new JsonObject();
        foreach (var (key, v) in fm ?? [])
        {
            if (!byKey.TryGetValue(key, out var c))
            {
                throw new MountSourceException(M("noColumn", ("path", path), ("name", key)));
            }

            if ((now is not null && now.TryGetValue(key, out var was) && Same(was, v)) || (current is null && (c.ReadOnly.Length > 0 || v is null)))
            {
                continue; // For a new item, what SharePoint sets is left to it.
            }

            if (c.ReadOnly.Length > 0)
            {
                throw new MountSourceException(M("readOnlyColumn", ("path", path), ("name", key), ("why", c.ReadOnly)));
            }

            output[c.Name] = FieldValue(path, c, v);
            if (c.Type == "choice" && v is JsonArray)
            {
                output[c.Name + "@odata.type"] = "Collection(Edm.String)";
            }
        }
        return output;
    }

    private static JsonNode? FieldValue(string path, Column c, JsonNode? v)
    {
        MountSourceException Bad(string what) => new(M("expected", ("path", path), ("name", c.Key), ("what", what)));
        switch (c.Type)
        {
            case "text":
                if (v is JsonArray or JsonObject || IsBool(v))
                {
                    throw Bad(Expected["text"]);
                }

                var s = v is null ? "" : Str(v) ?? v.ToJsonString();
                if (c.MaxLength is > 0 && s.Length > c.MaxLength)
                {
                    throw Bad(Fill(Expected["maxLength"], ("max", c.MaxLength)));
                }

                return s;
            case "choice":
                foreach (var x in v is JsonArray arr ? [.. arr] : v is null ? [] : new JsonNode?[] { v })
                {
                    if (Str(x) is not { } name)
                    {
                        throw Bad(Expected["choiceName"]);
                    }

                    if (!c.FreeChoice && !c.Choices.Contains(name))
                    {
                        throw Bad(Fill(Expected["choice"], ("choices", string.Join(", ", c.Choices))));
                    }
                }
                return Copy(v);
            case "number" or "currency":
                if (v is not null && !IsNumber(v))
                {
                    throw Bad(Expected["number"]);
                }

                return Copy(v);
            case "boolean":
                if (!IsBool(v))
                {
                    throw Bad(Expected["boolean"]);
                }

                return Copy(v);
            case "dateTime":
                if (v is null || Str(v) == "")
                {
                    return null;
                }

                if (Str(v) is not { } d || !DatePattern().IsMatch(d))
                {
                    throw Bad(Expected["dateTime"]);
                }

                return d.Contains('T') ? d : d + "T00:00:00Z";
        }
        throw new MountSourceException(M("notEditable", ("path", path), ("name", c.Key)));
    }

    // ----- the source -----

    /// <inheritdoc/>
    public Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken) => GuardAsync(path, async () =>
    {
        var ct = cancellationToken;
        var loc = await this.WhereAsync(path, ct).ConfigureAwait(false);
        if (loc.Kind == "site")
        {
            int depth = loc.Top == "/" ? 0 : loc.Top.Count(c => c == '/');
            var names = await this.SiteNamesAsync(loc.Top, loc.Site, depth, true, ct).ConfigureAwait(false);
            return (IReadOnlyList<MountEntry>)[.. names.Order.Take(maxEntries).Select(kv => new MountEntry(kv.Key, true, 0, null, $"{kv.Value.Kind}:{kv.Value.Id}"))];
        }
        if (loc.Kind == "list")
        {
            var items = await this.ListItemsAsync(loc, maxEntries, ct).ConfigureAwait(false);
            var data = this._lists[loc.List];
            return [.. items.Select(x => new MountEntry(x.Name, false, Render(data, x.Item).Length, When(x.Item), Text(x.Item["eTag"])))];
        }
        if (loc.Kind == "item")
        {
            throw new MountSourceException(M("notDir", ("path", path)));
        }

        var rows = await this.PagesAsync(Dp(loc, tail: "/children") + $"?$select={Select}", maxEntries, ct).ConfigureAwait(false);
        return [.. rows.Select(Entry).OfType<MountEntry>()];
    });

    /// <inheritdoc/>
    public Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken) => GuardAsync(path, async () =>
    {
        var ct = cancellationToken;
        Loc loc;
        try { loc = await this.WhereAsync(path, ct).ConfigureAwait(false); }
        catch (Missing) { return null; }
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (loc.Kind is "site" or "list" || (loc.Kind == "drive" && loc.Rel == "/"))
        {
            return new MountEntry(name, true, 0, null, "");
        }

        if (loc.Kind == "item")
        {
            var it = await this.ItemOfAsync(loc, path, ct).ConfigureAwait(false);
            return it is null ? null : new MountEntry(name, false, Render(this._lists[loc.List], it).Length, When(it), Text(it["eTag"]));
        }
        var e = await this.ItemAsync(loc, path, ct).ConfigureAwait(false) is { } item ? Entry(item) : null;
        return e is null ? null : e with { Name = name };
    });

    /// <inheritdoc/>
    public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken) => GuardAsync(path, async () =>
    {
        var ct = cancellationToken;
        var loc = await this.WhereAsync(path, ct).ConfigureAwait(false);
        if (loc.Kind == "item")
        {
            var it = await this.ItemOfAsync(loc, path, ct).ConfigureAwait(false) ?? throw new Missing(M("missing", ("path", path)));
            return Render(this._lists[loc.List], it);
        }
        if (loc.Kind != "drive" || loc.Rel == "/")
        {
            throw new MountSourceException(M("isDir", ("path", path)));
        }

        var (status, rh, raw) = await this.Api.SendAsync("GET", this._apiUrl + Dp(loc, tail: "/content"), null, null, ct, limit: maxBytes).ConfigureAwait(false);
        if (status is 301 or 302 or 303 or 307 or 308)
        {
            var where = ConnectorApi.Header(rh, "Location") ?? "";
            if (!Uri.TryCreate(where, UriKind.Absolute, out var u) || u.Scheme != "https")
            {
                throw new MountSourceException(M("downloadNotHttps", ("path", path)));
            }

            (status, _, raw) = await this.Api.SendAsync("GET", where, null, null, ct, auth: false, limit: maxBytes).ConfigureAwait(false); // Pre-signed, so no token.
        }
        if (status == 404)
        {
            throw new Missing(M("goneSinceListed", ("path", path)));
        }

        if (status >= 300)
        {
            throw new MountSourceException(M("downloadFailed", ("path", path), ("status", status)));
        }

        if (raw.Length > maxBytes)
        {
            throw new MountSourceException(M("tooLarge", ("path", path)));
        }

        return raw;
    });

    /// <summary>
    /// Gets a file's label from its Microsoft Purview sensitivity labels and <see cref="GraphOptions.SensitivityLabels"/>.
    /// </summary>
    /// <remarks>
    /// Without a map, and for folders, list items and file types that carry no sensitivity label, it is <c>default</c> without
    /// a request. Otherwise it is one <c>extractSensitivityLabels</c> request, kept per file version. It throws when the label
    /// can't be known (a failed, refused, malformed or slow answer, or a label id the map lacks), which makes the file
    /// <see cref="LabelOptions.DefaultLabel"/>. A file whose content is a Word, Excel, PowerPoint or PDF document is looked
    /// up whatever its name, since a rename keeps the label inside it. The answer is kept per path and content.
    /// </remarks>
    /// <param name="path">The file's canonical path within the source.</param>
    /// <param name="entry">The file's entry.</param>
    /// <param name="content">The content just read.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The join of the mapped labels of the file's sensitivity labels.</returns>
    [System.Diagnostics.CodeAnalysis.Experimental("TW015")]
    public async Task<DataLabel> LabelAsync(string path, MountEntry entry, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(entry);
        if (this._labels is null || entry.IsDir || !(s_labelled.Contains(System.IO.Path.GetExtension(path)) || LooksLabelled(content.Span)))
        {
            return default;
        }

        var key = path + "\n" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content.Span));
        if (this._labelCache.TryGetValue(key, out var known))
        {
            return known;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(this.LabelTimeout);
        var loc = await this.WhereAsync(path, cts.Token).ConfigureAwait(false);
        if (loc.Kind != "drive" || loc.Rel == "/")
        {
            return default; // A list item holds columns, not a document.
        }

        var (status, _, raw) = await this.Api.SendAsync("POST", this._apiUrl + Dp(loc, tail: "/extractSensitivityLabels"), [], null, cts.Token,
            limit: MaxLabelResponse, idempotent: true).ConfigureAwait(false);
        if (status != 200 || raw.Length > MaxLabelResponse)
        {
            throw new MountSourceException($"sensitivity labels: Microsoft Graph answered HTTP {status.ToString(CultureInfo.InvariantCulture)}"
                + (raw.Length > MaxLabelResponse ? $" with over {MaxLabelResponse.ToString(CultureInfo.InvariantCulture)} bytes" : ""));
        }

        // Learn's example wraps the result in "value"; take the bare object too.
        if (!TryParse(Encoding.UTF8.GetString(raw), out var answer) || answer is not JsonObject top
            || (top["value"] as JsonObject ?? top)["labels"] is not JsonArray labels)
        {
            throw new MountSourceException("sensitivity labels: Microsoft Graph sent an answer without a labels array");
        }

        DataLabel label = default;
        foreach (var row in labels)
        {
            if (Str((row as JsonObject)?["sensitivityLabelId"]) is not { Length: <= 64 } id || !Guid.TryParse(id, out var g))
            {
                throw new MountSourceException("sensitivity labels: Microsoft Graph sent a label without a usable id");
            }

            if (!this._labels.TryGetValue(g, out var mapped))
            {
                throw new MountSourceException($"sensitivity labels: {g:D} is not in GraphOptions.SensitivityLabels");
            }

            label = label.Join(mapped);
        }

        if (this._labelCache.Count >= MaxLabelCache)
        {
            this._labelCache.Clear();
        }

        this._labelCache[key] = label;
        return label;
    }

    private static readonly byte[] s_ole = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]; // An OLE compound file: .doc, .xls, .ppt.

    /// <summary>
    /// Says whether content is an Office Open XML package, an older Office (OLE) file or a PDF, whatever its name.
    /// </summary>
    internal static bool LooksLabelled(ReadOnlySpan<byte> content) =>
        content.StartsWith("%PDF-"u8) || content.StartsWith(s_ole)
        || (content.StartsWith("PK\u0003\u0004"u8) && content[..Math.Min(content.Length, 4096)].IndexOf("[Content_Types].xml"u8) >= 0);

    /// <inheritdoc/>
    public Task<string> WriteAsync(string path, byte[] data, string? expectedVersion, CancellationToken cancellationToken) => GuardAsync(path, async () =>
    {
        var ct = cancellationToken;
        var loc = await this.WhereNewAsync(path, ct).ConfigureAwait(false);
        if (loc.Kind == "item")
        {
            return await this.WriteItemAsync(loc, path, data, expectedVersion, ct).ConfigureAwait(false);
        }

        if (loc.Kind != "drive" || loc.Rel == "/")
        {
            throw new MountSourceException(M("filesInLibrary", ("path", path)));
        }

        CheckName(path, loc, loc.Rel);
        JsonObject got;
        try
        {
            if (data.Length <= SimpleUpload)
            {
                var url = Dp(loc, tail: "/content") + (string.IsNullOrEmpty(expectedVersion) ? "?@microsoft.graph.conflictBehavior=fail" : "");
                var hs = H(("Content-Type", "application/octet-stream"));
                hs.AddRange(IfMatch(expectedVersion) ?? []);
                var (status, _, raw) = await this.Api.SendAsync("PUT", this._apiUrl + url, data, hs, ct).ConfigureAwait(false);
                got = this.Api.Answer(status, raw);
            }
            else
            {
                got = await this.UploadAsync(loc, path, data, expectedVersion, ct).ConfigureAwait(false);
            }
        }
        catch (ApiError e) { throw Refusal(path, e); }
        return Tag(got);
    });

    private async Task<JsonObject> UploadAsync(Loc loc, string path, byte[] data, string? expected, CancellationToken ct)
    {
        var s = await this.CallAsync("POST", Dp(loc, tail: "/createUploadSession"),
            new JsonObject { ["item"] = new JsonObject { ["@microsoft.graph.conflictBehavior"] = string.IsNullOrEmpty(expected) ? "fail" : "replace" } }, IfMatch(expected), ct).ConfigureAwait(false);
        var url = Str(s["uploadUrl"]);
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https")
        {
            throw new MountSourceException(M("noUploadLink", ("path", path)));
        }

        try
        {
            for (int start = 0; start < data.Length; start += Chunk)
            {
                var part = data[start..Math.Min(data.Length, start + Chunk)];
                var range = $"bytes {start}-{start + part.Length - 1}/{data.Length}";
                var (status, _, raw) = await this.Api.SendAsync("PUT", url, part, H(("Content-Range", range)), ct, auth: false).ConfigureAwait(false); // Pre-signed.
                if (status is 200 or 201)
                {
                    return this.Api.Answer(status, raw);
                }

                if (status != 202)
                {
                    this.Api.Answer(status, raw);
                }
            }
            throw new MountSourceException(M("uploadEnded", ("path", path)));
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // The call may be out of time; the session is removed anyway.
            try { await this.Api.SendAsync("DELETE", url, null, null, cleanup.Token, auth: false).ConfigureAwait(false); } catch (Exception) { }
            throw;
        }
    }

    /// <summary>
    /// Finds where a path that may not exist yet would go. Its parent must exist.
    /// </summary>
    private async Task<Loc> WhereNewAsync(string path, CancellationToken ct)
    {
        try { return await this.WhereAsync(path, ct).ConfigureAwait(false); }
        catch (Missing)
        {
            int slash = path.LastIndexOf('/');
            var (parent, name) = (path[..slash], path[(slash + 1)..]);
            var loc = await this.WhereAsync(parent.Length == 0 ? "/" : parent, ct).ConfigureAwait(false);
            return loc.Kind switch
            {
                "drive" => loc with { Rel = loc.Rel.TrimEnd('/') + "/" + name },
                "list" => new Loc("item", loc.Top, Site: loc.Site, List: loc.List, Rel: name),
                "site" => new Loc("new-in-site", loc.Top, Site: loc.Site, Rel: name),
                _ => throw new MountSourceException(M("notDir", ("path", path))),
            };
        }
    }

    private async Task<string> WriteItemAsync(Loc loc, string path, byte[] data, string? expected, CancellationToken ct)
    {
        if (!loc.Rel.EndsWith(".md", StringComparison.Ordinal))
        {
            throw new MountSourceException(M("itemsAreMd", ("path", path)));
        }

        if (data.Length > MaxItemBytes)
        {
            throw new MountSourceException(M("itemTooLarge", ("path", path), ("max", MaxItemBytes)));
        }

        string text;
        try { text = new UTF8Encoding(false, true).GetString(data); }
        catch (DecoderFallbackException) { throw new MountSourceException(M("itemUtf8", ("path", path))); }
        var cols = await this.ColumnsAsync(loc, false, ct).ConfigureAwait(false);
        var items = $"/sites/{loc.Site}/lists/{loc.List}/items";
        JsonObject got;
        try
        {
            if (expected is null)
            {
                var fields = Fields(path, cols, text, null);
                fields["Title"] = loc.Rel[..^3];
                got = await this.CallAsync("POST", items, new JsonObject { ["fields"] = fields }, null, ct).ConfigureAwait(false);
                if (Str(got["id"]) is { } id && OkId(id))
                {
                    cols.Change(n => n[loc.Rel] = id);
                }

                return Text(got["eTag"]);
            }
            var it = await this.ItemOfAsync(loc, path, ct).ConfigureAwait(false) ?? throw new MountConflictException(M("deleted", ("path", path)));
            var changed = Fields(path, cols, text, Render(cols, it));
            if (changed.Count == 0)
            {
                return Text(it["eTag"]);
            }

            got = await this.CallAsync("PATCH", $"{items}/{Str(it["id"])}/fields", changed, IfMatch(expected), ct).ConfigureAwait(false);
        }
        catch (ApiError e) { throw Refusal(path, e); }
        var tag = Text(got["@odata.etag"]);
        return tag.Length > 0 ? tag : Text((await this.ItemOfAsync(loc, path, ct).ConfigureAwait(false))?["eTag"]);
    }

    /// <inheritdoc/>
    public Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => GuardAsync(path, async () =>
    {
        var ct = cancellationToken;
        var loc = await this.WhereAsync(path, ct).ConfigureAwait(false);
        if (loc.Kind is "site" or "list" || (loc.Kind == "drive" && loc.Rel == "/"))
        {
            throw new MountSourceException(M("noDeleteContainer", ("path", path)));
        }

        if (loc.Kind == "item")
        {
            var it = await this.ItemOfAsync(loc, path, ct).ConfigureAwait(false) ?? throw new MountConflictException(M("deleted", ("path", path)));
            await this.CallAsync("DELETE", $"/sites/{loc.Site}/lists/{loc.List}/items/{Str(it["id"])}", null, IfMatch(expectedVersion), ct).ConfigureAwait(false);
            this._lists[loc.List].Change(n => n.Remove(loc.Rel));
            return true;
        }
        var item = await this.ItemAsync(loc, path, ct).ConfigureAwait(false) ?? throw new MountConflictException(M("deleted", ("path", path)));
        if (item.ContainsKey("folder"))
        {
            if ((await this.PagesAsync(Dp(loc, tail: "/children") + "?$select=id,name", 1, ct).ConfigureAwait(false)).Count > 0)
            {
                throw new MountSourceException(M("notEmpty", ("path", path)));
            }

            await this.CallAsync("DELETE", Dp(loc), null, null, ct).ConfigureAwait(false);
        }
        else
        {
            await this.CallAsync("DELETE", Dp(loc), null, IfMatch(expectedVersion), ct).ConfigureAwait(false);
        }

        return true;
    });

    /// <inheritdoc/>
    public Task<string?> MkdirAsync(string path, CancellationToken cancellationToken) => GuardAsync(path, async () =>
    {
        var loc = await this.WhereNewAsync(path, cancellationToken).ConfigureAwait(false);
        if (loc.Kind == "new-in-site")
        {
            throw new MountSourceException(M("noCreateContainer", ("path", path)));
        }

        if (loc.Kind is "item" or "list")
        {
            throw new MountSourceException(M("noFolderInList", ("path", path)));
        }

        if (loc.Kind != "drive" || loc.Rel == "/")
        {
            throw new MountConflictException(M("exists", ("path", path)));
        }

        CheckName(path, loc, loc.Rel);
        int slash = loc.Rel.LastIndexOf('/');
        var (parent, name) = (loc.Rel[..slash], loc.Rel[(slash + 1)..]);
        var got = await this.CallAsync("POST", Dp(loc, parent.Length == 0 ? "/" : parent, "/children"),
            new JsonObject { ["name"] = name, ["folder"] = new JsonObject(), ["@microsoft.graph.conflictBehavior"] = "fail" }, null, cancellationToken).ConfigureAwait(false);
        return Text(got["eTag"]) is { Length: > 0 } v ? v : null;
    });

    /// <inheritdoc/>
    public Task<string?> RenameAsync(string path, string to, string? expectedVersion, CancellationToken cancellationToken) => GuardAsync(path, async () =>
    {
        var ct = cancellationToken;
        var src = await this.WhereAsync(path, ct).ConfigureAwait(false);
        var dst = await this.WhereNewAsync(to, ct).ConfigureAwait(false);
        if (src.Kind is "site" or "list" || (src.Kind == "drive" && src.Rel == "/"))
        {
            throw new MountSourceException(M("noRenameContainer", ("path", path)));
        }

        if (src.Kind == "item")
        {
            if (dst.Kind != "item")
            {
                throw new MountSourceException(M("itemToList", ("path", to)));
            }

            if (dst.List != src.List)
            {
                return await this.CopyItemAsync(src, dst, path, to, expectedVersion, ct).ConfigureAwait(false);
            }

            if (!dst.Rel.EndsWith(".md", StringComparison.Ordinal))
            {
                throw new MountSourceException(M("itemsAreMd", ("path", to)));
            }

            var it = await this.ItemOfAsync(src, path, ct).ConfigureAwait(false) ?? throw new MountConflictException(M("deleted", ("path", path)));
            var id = Str(it["id"])!;
            var patched = await this.CallAsync("PATCH", $"/sites/{src.Site}/lists/{src.List}/items/{id}/fields", new JsonObject { ["Title"] = dst.Rel[..^3] }, IfMatch(expectedVersion), ct).ConfigureAwait(false);
            this._lists[src.List].Change(n => { n[dst.Rel] = n.Remove(src.Rel, out var was) ? was : id; });
            return Text(patched["@odata.etag"]) is { Length: > 0 } v ? v : null;
        }
        if (dst.Kind != "drive" || dst.Rel == "/")
        {
            throw new MountSourceException(M("fileToLibrary", ("path", to)));
        }

        CheckName(to, dst, dst.Rel);
        if (dst.Drive != src.Drive)
        {
            return await this.CopyDriveAsync(src, dst, path, to, expectedVersion, ct).ConfigureAwait(false);
        }

        var item = await this.ItemAsync(src, path, ct).ConfigureAwait(false) ?? throw new MountConflictException(M("deleted", ("path", path)));
        var body = new JsonObject { ["name"] = dst.Rel[(dst.Rel.LastIndexOf('/') + 1)..] };
        string Parent(string rel) => rel[..rel.LastIndexOf('/')] is { Length: > 0 } p ? p : "/";
        if (Parent(dst.Rel) != Parent(src.Rel))
        {
            var p = await this.ItemAsync(dst, to, ct, Parent(dst.Rel)).ConfigureAwait(false);
            if (p is null || !p.ContainsKey("folder") || Str(p["id"]) is not { } pid || !OkId(pid))
            {
                throw new MountSourceException(M("noTargetFolder", ("path", to)));
            }

            body["parentReference"] = new JsonObject { ["id"] = pid };
        }
        var got = await this.CallAsync("PATCH", Dp(src), body, item.ContainsKey("folder") ? null : IfMatch(expectedVersion), ct).ConfigureAwait(false);
        return Tag(got) is { Length: > 0 } version ? version : null;
    });

    // ----- moves between libraries, lists and sites: a copy and a delete -----

    private async Task<string?> CopyDriveAsync(Loc src, Loc dst, string path, string to, string? expected, CancellationToken ct)
    {
        var it = await this.ItemAsync(src, path, ct).ConfigureAwait(false) ?? throw new MountConflictException(M("deleted", ("path", path)));
        bool file = it.ContainsKey("file");
        if (file && !string.IsNullOrEmpty(expected) && Tag(it) != expected)
        {
            throw new MountConflictException(M("changed", ("path", path)));
        }

        var budget = new long[] { MaxCopyEntries, MaxCopyBytes };
        var version = await this.CopyTreeAsync(src, dst, path, to, it, budget, ct).ConfigureAwait(false);
        try { await this.CallAsync("DELETE", Dp(src), null, file ? IfMatch(expected) : null, ct).ConfigureAwait(false); }
        catch (ApiError e) { throw new MountSourceException(M("copiedNotDeleted", ("path", path), ("to", to), ("reason", Refusal(path, e).Message))); }
        return version;
    }

    private async Task<string?> CopyTreeAsync(Loc src, Loc dst, string path, string to, JsonObject it, long[] budget, CancellationToken ct)
    {
        if (--budget[0] < 0)
        {
            throw new MountSourceException(M("copyTooMany", ("path", path), ("max", MaxCopyEntries)));
        }

        if (it.ContainsKey("folder"))
        {
            var version = await this.MkdirAsync(to, ct).ConfigureAwait(false);
            foreach (var child in await this.PagesAsync(Dp(src, tail: "/children") + $"?$select={Select}", MaxCopyEntries, ct).ConfigureAwait(false))
            {
                if (Str(child["name"]) is not { } name || Entry(child) is null)
                {
                    continue;
                }

                var s = src with { Rel = src.Rel.TrimEnd('/') + "/" + name };
                var d = dst with { Rel = dst.Rel.TrimEnd('/') + "/" + name };
                CheckName(to + "/" + name, d, d.Rel);
                await this.CopyTreeAsync(s, d, path + "/" + name, to + "/" + name, child, budget, ct).ConfigureAwait(false);
            }
            return version;
        }
        long size = Int(it["size"]) ?? MaxCopyBytes;
        budget[1] -= size;
        if (budget[1] < 0)
        {
            throw new MountSourceException(M("copyTooLarge", ("path", path), ("max", MaxCopyBytes)));
        }

        var data = await this.ReadAsync(path, Math.Max(size, 0) + 1, ct).ConfigureAwait(false);
        return await this.WriteAsync(to, data, null, ct).ConfigureAwait(false);
    }

    private async Task<string?> CopyItemAsync(Loc src, Loc dst, string path, string to, string? expected, CancellationToken ct)
    {
        var it = await this.ItemOfAsync(src, path, ct).ConfigureAwait(false) ?? throw new MountConflictException(M("deleted", ("path", path)));
        if (!string.IsNullOrEmpty(expected) && Text(it["eTag"]) != expected)
        {
            throw new MountConflictException(M("changed", ("path", path)));
        }

        var (fm, _) = SplitFrontMatter(path, Encoding.UTF8.GetString(Render(this._lists[src.List], it)));
        var target = await this.ColumnsAsync(dst, false, ct).ConfigureAwait(false);
        var keep = target.Columns.Where(c => c.ReadOnly.Length == 0).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var text = FrontMatter((fm ?? []).Where(kv => keep.Contains(kv.Key) && kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal));
        var version = await this.WriteItemAsync(dst, to, Encoding.UTF8.GetBytes(text), null, ct).ConfigureAwait(false);
        try { await this.CallAsync("DELETE", $"/sites/{src.Site}/lists/{src.List}/items/{Str(it["id"])}", null, IfMatch(expected), ct).ConfigureAwait(false); }
        catch (ApiError e) { throw new MountSourceException(M("copiedNotDeleted", ("path", path), ("to", to), ("reason", Refusal(path, e).Message))); }
        this._lists[src.List].Change(n => n.Remove(src.Rel));
        return version;
    }

    // ----- helpers -----

    private static MountEntry? Entry(JsonObject it)
    {
        if (Str(it["name"]) is not { } name)
        {
            return null;
        }

        if (it["folder"] is JsonObject)
        {
            return new MountEntry(name, true, 0, When(it), Text(it["eTag"]));
        }

        if (it["file"] is JsonObject)
        {
            long? size = Int(it["size"]) is >= 0 and var n ? n : null;
            return new MountEntry(name, false, size, When(it), Tag(it));
        }
        return null; // A OneNote notebook, a link, or anything else that is neither a file nor a folder.
    }

    /// <summary>
    /// Reads a JSON integer, or returns <see langword="null"/> for anything else (a fraction, a string, ...).
    /// </summary>
    private static long? Int(JsonNode? n) => IsNumber(n) && long.TryParse(n!.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static DateTime? When(JsonObject it) =>
        DateTimeOffset.TryParse(Str(it["lastModifiedDateTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.UtcDateTime : null;

    private static string Text(JsonNode? v) => Text(Str(v));
    /// <summary>
    /// Gets a file's version: its cTag (which changes with the content only), or else its eTag.
    /// </summary>
    private static string Tag(JsonObject it) => Text(Str(it["cTag"]) is { Length: > 0 } c ? c : Str(it["eTag"]));
    private static string Text(string? s) => s is null ? "" : s.Length > MaxVersion ? s[..MaxVersion] : s;

    private static bool OkId(string? v) => v is not null && IdPattern().IsMatch(v);

    /// <summary>
    /// Checks an id from a response or the host before it goes into a URL's path.
    /// </summary>
    private static string SafeId(string? v) => OkId(v) ? v! : throw new MountSourceException(M("badId"));

    private static string WebPath(string? url) => url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) ? Uri.UnescapeDataString(u.AbsolutePath) : "";

    /// <summary>
    /// Builds the Graph URL of a site from its web URL (https://host/sites/x), host:/sites/x, or its id.
    /// </summary>
    internal static string SiteUrl(string site)
    {
        if (site.StartsWith("https://", StringComparison.Ordinal))
        {
            var u = new Uri(site);
            var p = Uri.UnescapeDataString(u.AbsolutePath).TrimEnd('/');
            return $"/sites/{Quote(u.Host.ToLowerInvariant())}:{Quote(p.Length == 0 ? "/" : p)}";
        }
        int colon = site.IndexOf(':');
        if (colon >= 0 && site.Contains('/'))
        {
            return $"/sites/{Quote(site[..colon])}:{Quote(site[(colon + 1)..])}";
        }

        return $"/sites/{SafeId(site)}";
    }
}

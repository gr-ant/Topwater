// Copyright (c) Grant Miller. Licensed under the MIT License.

// A live web page as a mount source (docs/browser.md). Microsoft Playwright drives a browser that the host owns, and Topwater
// fetches every request the page makes under the host's web policy, so the browser itself reaches nothing. The page shows as a
// sysfs-like tree: files to read (url, title, text.md, tree.txt, an element's value) and files whose write is an action (click,
// value, submit). The tree changes after every action, so the source is volatile and the mount lists it again after each write.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Topwater.Connectors;

namespace Topwater.Browser;

/// <summary>
/// Provides options for how a <see cref="BrowserSource"/> reaches the web and how much of a page it shows.
/// </summary>
[Experimental("TW002")]
public sealed class BrowserSourceOptions
{
    /// <summary>
    /// Gets the sites the page may load anything from, and the limits on its requests (docs/web.md). This is required.
    /// </summary>
    /// <remarks>
    /// Forms post, so add <c>"POST"</c> to <see cref="WebPolicy.Methods"/> for them. <see cref="WebPolicy.MaxRequestsPerCall"/>
    /// counts the requests of one action (a navigation, a click, and so on) and what the page fetches until the next one.
    /// </remarks>
    public required WebPolicy Policy { get; init; }
    /// <summary>
    /// Gets your name for the mount in snapshots. It must never be a secret.
    /// </summary>
    public string Id { get; init; } = "page";
    /// <summary>
    /// Gets the time one browser operation (a click, a navigation, a screenshot) may take. The call's own limit still applies.
    /// </summary>
    public TimeSpan ActionTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>
    /// Gets how long to wait after an action for the page's requests to stop. A navigation the action started may take up to
    /// <see cref="ActionTimeout"/>.
    /// </summary>
    public TimeSpan SettleTimeout { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>
    /// Gets the most interactive elements shown under elements/. The rest appear only in tree.txt.
    /// </summary>
    public int MaxElements { get; init; } = 300;
    /// <summary>
    /// Gets the most bytes of text.md, and of tree.txt.
    /// </summary>
    public int MaxTextBytes { get; init; } = 200_000;
    /// <summary>
    /// Gets the most bytes of screenshot.png.
    /// </summary>
    public int MaxScreenshotBytes { get; init; } = 5_000_000;
    /// <summary>
    /// Gets the most characters of a value read or written.
    /// </summary>
    public int MaxValueLength { get; init; } = 100_000;
    /// <summary>
    /// Gets the most bytes of a file given to an upload field.
    /// </summary>
    public int MaxUploadBytes { get; init; } = 1_000_000;
    /// <summary>
    /// Gets the kinds of request (Playwright's resource types, such as <c>"image"</c>, <c>"media"</c> and <c>"font"</c>) that are
    /// answered in the browser without going to the network.
    /// </summary>
    /// <remarks>
    /// An image gets a blank 1x1 GIF, so the page's load handlers run and the sizes the page gives stay; anything else fails as a
    /// request the browser blocked. Screenshots show blank images. An empty collection loads everything.
    /// </remarks>
    public IReadOnlyCollection<string> SkippedResourceTypes { get; init; } = ["image", "media", "font"];
    /// <summary>
    /// Gets the most bytes of scripts, style sheets, images and fonts kept for the source's life, when the site lets anyone
    /// keep them. Zero keeps none.
    /// </summary>
    public long CacheBytes { get; init; } = 20_000_000;
}

/// <summary>
/// Shows a web page as a mount source (docs/browser.md).
/// </summary>
/// <remarks>
/// The host launches the browser and owns it. The source routes every request of the page's browser context through
/// Topwater's <see cref="WebPolicy"/> and shows the page as files. Mount it live:
/// <code>
/// await using var page = await BrowserSource.LaunchAsync(new() { Policy = new() { Domains = ["example.com"] } }, "https://example.com/");
/// await shell.MountAsync("/web", page, MountMode.Live);
/// </code>
/// </remarks>
[Experimental("TW002")]
public sealed partial class BrowserSource : IMountSource, IAsyncDisposable
{
    /// <summary>
    /// Gets the Chromium flags that leave the browser no network of its own.
    /// </summary>
    /// <remarks>
    /// With them every name fails to resolve, and anything not routed through the source (service workers, WebRTC,
    /// prefetching) meets a proxy that isn't there. <see cref="LaunchAsync"/> uses them; pass them when you launch the browser
    /// yourself.
    /// </remarks>
    public static IReadOnlyList<string> LaunchArgs { get; } =
    [
        "--host-resolver-rules=MAP * ~NOTFOUND", "--proxy-server=socks5://127.0.0.1:9", "--proxy-bypass-list=<-loopback>",
        "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--no-pings",
    ];

    private const int ReadMs = 2000; // A read waits this long for its element.
    private const int MaxHtmlChars = 5_000_000; // The most characters of the page's HTML turned into text.md.
    private const int MaxFieldsJson = 1_000_000;
    private const int MaxKept = 20; // The most refused requests and notes kept for status.
    private const int MaxInputs = 50; // The most file and password fields looked at.
    private const int MaxGrants = 100; // The most redirects waiting to be followed with the credential.
    private static readonly TimeSpan s_quiet = TimeSpan.FromMilliseconds(300);

    private static readonly string[] s_rootFiles = ["url", "title", "status", "text.md", "tree.txt", "screenshot.png", "dialog", "back", "forward", "reload"];
    private static readonly string[] s_rootWritable = ["url", "back", "forward", "reload", "dialog"];
    private static readonly HashSet<string> s_droppedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "accept-encoding", "if-none-match", "if-modified-since", "if-range", "if-match", "if-unmodified-since" };
    private static readonly HashSet<string> s_droppedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "content-length", "transfer-encoding", "connection", "keep-alive", "content-encoding" };

    // What the agent sees (the mount puts "mount: <machine path>: " before a write's error).
    internal static readonly Dictionary<string, string> Messages = new()
    {
        ["noFile"] = "no such file on the page",
        ["readOnly"] = "{file} can't be written; the files to write here are {writable}",
        ["gone"] = "the element is no longer on the page",
        ["disabled"] = "the element is disabled",
        ["fullUrl"] = "give a full http:// or https:// URL",
        ["timedOut"] = "the page did not answer in time",
        ["loadFailed"] = "the page could not be loaded ({error})",
        ["browserFailed"] = "the browser could not do it",
        ["noBack"] = "there is no earlier page",
        ["noForward"] = "there is no later page",
        ["dialogWord"] = "write accept, accept TEXT (the answer to a prompt) or dismiss",
        ["noOption"] = "{value}: not one of the options ({options})",
        ["useUpload"] = "a file field takes a file: cp FILE elements/{dir}/upload/",
        ["noText"] = "this element takes no text; click it, or write keys to press",
        ["tooLong"] = "longer than {limit} characters",
        ["uploadTooLarge"] = "the file is larger than {limit} bytes",
        ["key"] = "{key}: not a key (Enter, Tab, ArrowDown, Control+A, a)",
        ["checkedWord"] = "write 1 or 0",
        ["fieldsJson"] = "fields.json takes a JSON object of field names and values",
        ["noField"] = "{field}: no such field (the fields are {fields})",
        ["fieldBool"] = "{field}: a checkbox or radio button takes true or false",
        ["incomplete"] = "the form is not complete: {problems}",
        ["tooLarge"] = "too large to show",
        ["responseTooLarge"] = "the response is larger than the web policy allows",
        ["responseCut"] = "the response ended early",
        ["encoding"] = "the response is compressed in a way Topwater doesn't read ({encoding})",
        ["scheme"] = "only http and https may be loaded ({scheme}:)",
        ["badUrl"] = "not a valid URL",
        ["resolve"] = "could not resolve the host",
        ["connect"] = "could not connect",
        ["requestTimedOut"] = "the request timed out",
        ["tls"] = "the TLS handshake failed",
        ["badHeader"] = "the request's headers are malformed or too large",
        ["failed"] = "the request failed",
        ["websocket"] = "WebSockets are not offered to the page",
        ["download"] = "a download was blocked: {name}",
        ["popup"] = "the page opened a new window ({url}); it is shown here instead",
        ["loading"] = "the page was still loading when the action ended",
        ["busy"] = "the page is not responding",
    };

    private static string Msg(string key, params (string, object)[] values) => ConnectorCommon.Fill(Messages[key], values);

    private readonly IPage _page;
    private readonly IBrowserContext _context;
    private readonly BrowserSourceOptions _options;
    private readonly WebSession _web;
    private readonly ResponseCache _cache;
    private readonly Func<IRoute, Task> _route;
    private readonly Task _ready;
    private readonly SemaphoreSlim _gate = new(1, 1); // One action or snapshot at a time, until its browser call really ends.
    private readonly CancellationTokenSource _life = new();
    private readonly object _lock = new();
    private PageTree _tree = PageTree.Empty;
    private string? _treeVersion; // The page's version when _tree was read; null after an action.
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    // What happened since the last action, for status and dialog (guarded by _lock).
    private readonly List<(string Url, string Why)> _refused = [];
    private readonly List<string> _notes = [];
    private string? _lastError, _navRefused, _dialog, _answer;
    private int? _status;
    private IPage? _popup;
    private readonly HashSet<string> _grants = new(StringComparer.Ordinal); // The next hops of same-site redirects that carried the credential.
    private int _agentNav; // 1 while the agent's own navigation (url, back, forward, reload) has not been asked for yet.
    private int _inflight, _epoch; // Requests in flight that the current action started, or that the page fetched since.
    private long _activity = DateTime.UtcNow.Ticks;
    private long _heldUntil; // When the operation holding the gate is past its limit.
    private bool _navPending;

    /// <summary>
    /// Initializes a new instance of the <see cref="BrowserSource"/> class that shows <paramref name="page"/>, a page of a
    /// browser you launched.
    /// </summary>
    /// <remarks>
    /// Launch the browser with <see cref="LaunchArgs"/> and <c>ChromiumSandbox = true</c>, and create the page's context with
    /// downloads off and service workers blocked. From now on every request of the page's browser context goes through <see cref="BrowserSourceOptions.Policy"/>,
    /// so create the source before the page loads anything.
    /// </remarks>
    /// <param name="page">The page to show.</param>
    /// <param name="options">The options, including the web policy.</param>
    /// <exception cref="ArgumentNullException"><paramref name="page"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The web policy in <paramref name="options"/> is not valid.</exception>
    public BrowserSource(IPage page, BrowserSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(options);
        this._page = page;
        this._context = page.Context;
        this._options = options;
        this._web = new WebSession(options.Policy); // This checks the policy.
        this._cache = new ResponseCache(options.CacheBytes);
        this._route = this.RouteAsync;
        this._page.Dialog += (_, d) => _ = this.AnswerAsync(d);
        this._page.Download += (_, d) =>
        {
            this.Note(Msg("download", ("name", Cut(d.SuggestedFilename, 200))));
            _ = d.CancelAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        };
        this._page.Popup += (_, p) => this.OnPopup(p);
        this._page.Load += (_, _) => this._navPending = false;
        this._ready = this.InstallAsync();
    }

    /// <summary>
    /// Keeps only the newest window that the page, or a window it opened, opened. A page that opens windows in a loop would
    /// otherwise fill the host's memory with them.
    /// </summary>
    private void OnPopup(IPage p)
    {
        p.Popup += (_, q) => this.OnPopup(q);
        IPage? old;
        lock (this._lock) { old = this._popup; this._popup = p; }
        if (old != null)
        {
            _ = old.CloseAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    private async Task InstallAsync()
    {
        await this._context.AddInitScriptAsync(VersionJs).ConfigureAwait(false);
        await this._context.RouteAsync("**/*", this._route).ConfigureAwait(false);
        await this._context.RouteWebSocketAsync("**", ws =>
        {
            this.Refused(ws.Url, Msg("websocket"));
            _ = ws.CloseAsync(new() { Code = 1008, Reason = "blocked" }).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Launches headless Chromium with <see cref="LaunchArgs"/> and its sandbox on (downloads off, service workers blocked), opens
    /// a page and, when <paramref name="url"/> is given, loads it.
    /// </summary>
    /// <remarks>
    /// The source owns that browser and closes it when disposed. Where Chromium's sandbox can't start (as root, or without user
    /// namespaces), the launch fails; see docs/browser.md.
    /// </remarks>
    /// <param name="options">The options, including the web policy.</param>
    /// <param name="url">The page to load first, or <see langword="null"/> to start blank.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The source showing the new page.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<BrowserSource> LaunchAsync(BrowserSourceOptions options, string? url = null, CancellationToken cancellationToken = default) => OffContext.Run(async () =>
    {
        var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        try
        {
            // Playwright turns Chromium's sandbox off unless asked; without it a bug in the page's renderer runs as the host's user.
            var browser = await playwright.Chromium.LaunchAsync(new() { Args = [.. LaunchArgs], ChromiumSandbox = true }).ConfigureAwait(false);
            var context = await browser.NewContextAsync(new()
            {
                AcceptDownloads = false, ServiceWorkers = ServiceWorkerPolicy.Block, ViewportSize = new() { Width = 1280, Height = 800 },
            }).ConfigureAwait(false);
            var source = new BrowserSource(await context.NewPageAsync().ConfigureAwait(false), options) { _playwright = playwright, _browser = browser };
            await source._ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (url != null)
            {
                await source.OpenAsync(url, cancellationToken).ConfigureAwait(false);
            }

            return source;
        }
        catch
        {
            playwright.Dispose();
            throw;
        }
    });

    /// <summary>
    /// Loads <paramref name="url"/> under the policy, as writing it to the url file does. The host uses it for a start page.
    /// </summary>
    /// <param name="url">The URL to load.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the page has loaded and settled.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public Task OpenAsync(string url, CancellationToken cancellationToken = default) => OffContext.Run(async () =>
    {
        await this._ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await this.ActAsync(() => this.GoAsync(url), cancellationToken).ConfigureAwait(false);
    });

    /// <summary>
    /// Gets the page, for the host. It is never shown to the agent.
    /// </summary>
    public IPage Page => this._page;

    /// <inheritdoc/>
    public string Type => "browser";
    /// <inheritdoc/>
    public string Id => this._options.Id;
    /// <inheritdoc/>
    public MountCapabilities Capabilities => MountCapabilities.Write;
    /// <inheritdoc/>
    public bool Volatile => true;

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        this._life.Cancel();
        this._cache.Clear();
        try
        {
            if (this._browser != null)
            {
                await this._browser.CloseAsync().ConfigureAwait(false);
            }
            else
            {
                await this._context.UnrouteAsync("**/*", this._route).ConfigureAwait(false);
            }
        }
        catch (PlaywrightException) { }
        this._playwright?.Dispose();
    }

    // ---------- the tree ----------

    /// <summary>
    /// Gets the entries (name, and whether it is a directory) of a directory of the tree, or <see langword="null"/> when there
    /// is no such directory.
    /// </summary>
    private static List<(string Name, bool Dir)>? Children(string path, PageTree t)
    {
        if (path == "/")
        {
            return [.. s_rootFiles.Select(n => (n, false)), ("elements", true), ("forms", true)];
        }

        if (path == "/elements")
        {
            return [.. t.Elements.Select(e => (e.Dir, true))];
        }

        if (path == "/forms")
        {
            return [.. t.Forms.Select(f => (f, true))];
        }

        var parts = path.Split('/');
        if (parts.Length >= 3 && parts[1] == "elements" && t.ByDir.TryGetValue(parts[2], out var e))
        {
            return parts.Length == 3 ? [.. ElementFiles(e).Select(f => (f, f == "upload"))] : parts.Length == 4 && parts[3] == "upload" && e.File ? [] : null;
        }

        if (parts.Length == 3 && parts[1] == "forms" && t.Forms.Contains(parts[2]))
        {
            return [("fields.json", false), ("submit", false)];
        }

        return null;
    }

    private static IEnumerable<string> ElementFiles(PageElement e)
    {
        if (e.FileIndex != null) { yield return "role"; yield return "name"; yield return "upload"; yield break; }
        foreach (var f in new[] { "role", "name", "description", "disabled", "focused", "click", "press" })
        {
            yield return f;
        }

        if (PageTree.HasValue.Contains(e.Role))
        {
            yield return "value";
        }

        if (PageTree.HasOptions.Contains(e.Role))
        {
            yield return "options";
        }

        if (PageTree.HasChecked.Contains(e.Role))
        {
            yield return "checked";
        }

        if (e.Role == "link")
        {
            yield return "href";
        }
    }

    private static readonly HashSet<string> s_elementWritable = ["click", "press", "value", "checked"];

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken)
    {
        await this._ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (path == "/")
        {
            this._tree = await this.GatedAsync(this.LookAsync, 2 * this._options.ActionTimeout, cancellationToken).ConfigureAwait(false); // A listing from the top is a new look at the page.
        }

        var kids = Children(path, this._tree) ?? throw new MountSourceException(Msg("noFile"));
        return [.. kids.Take(maxEntries).Select(k => new MountEntry(k.Name, k.Dir, k.Dir ? 0 : null))];
    }

    /// <inheritdoc/>
    public Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken)
    {
        if (path == "/")
        {
            return Task.FromResult<MountEntry?>(new MountEntry("", true));
        }

        int slash = path.LastIndexOf('/');
        var name = path[(slash + 1)..];
        var hit = Children(slash == 0 ? "/" : path[..slash], this._tree)?.FirstOrDefault(k => k.Name == name);
        return Task.FromResult(hit is { Name: not null } k ? new MountEntry(name, k.Dir, k.Dir ? 0 : null) : null);
    }

    /// <summary>
    /// Gets the tree as it is now: the last one when the page hasn't changed since it was read (no action, the same document,
    /// no change to its elements or its fields' values), otherwise a new snapshot.
    /// </summary>
    private async Task<PageTree> LookAsync()
    {
        string? version;
        try { version = await this._page.EvaluateAsync<string?>("() => typeof __topwaterVersion === 'function' ? String(__topwaterVersion()).slice(0, 100) : null").WaitAsync(TimeSpan.FromMilliseconds(ReadMs)).ConfigureAwait(false); }
        catch (Exception e) when (e is PlaywrightException or System.TimeoutException) { version = null; }
        if (version != null && version == this._treeVersion)
        {
            return this._tree;
        }

        var tree = await this.SnapshotAsync().ConfigureAwait(false);
        this._treeVersion = version; // Read before the snapshot, so a change made meanwhile is seen next time.
        return tree;
    }

    // Counts the changes to the document (elements, attributes, text) and the events that change a field's value, and adds a
    // digest of the fields' values for those a script sets without an event. Each document gets its own random id. The page
    // can see it but not replace it; even if it fooled it, the tree would only be as old as the last action.
    private const string VersionJs = """
        (() => {
          const id = Math.random().toString(36).slice(2);
          let n = 0;
          const bump = () => { n++; };
          new MutationObserver(bump).observe(document, { subtree: true, childList: true, attributes: true, characterData: true });
          for (const t of ['input', 'change', 'focusin', 'focusout', 'toggle']) addEventListener(t, bump, true);
          const fields = () => {
            let h = 0;
            const all = document.querySelectorAll('input,textarea,select');
            for (let i = 0; i < all.length && i < 500; i++) {
              const e = all[i], v = e.tagName === 'SELECT' ? String(e.selectedIndex) : String(e.value) + (e.checked ? '1' : '0');
              for (let k = 0; k < v.length && k < 1000; k++) h = (h * 31 + v.charCodeAt(k)) | 0;
            }
            return h;
          };
          Object.defineProperty(window, '__topwaterVersion', { value: () => id + ':' + n + ':' + fields() });
        })();
        """;

    /// <summary>
    /// Reads the page as it is now: the accessibility snapshot, its elements, the file fields and the forms.
    /// </summary>
    private async Task<PageTree> SnapshotAsync()
    {
        string yaml = "";
        for (int tries = 0; tries < 3; tries++)
        {
            try
            {
                var body = this._page.Locator("body");
                if (await body.CountAsync().ConfigureAwait(false) > 0)
                {
                    yaml = await body.AriaSnapshotAsync(new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
                }

                break;
            }
            catch (Exception e) when (e is PlaywrightException or TimeoutException && tries < 2) { await Task.Delay(200).ConfigureAwait(false); } // The page was between two documents.
            catch (Exception e) when (e is PlaywrightException or TimeoutException) { this.Note(Msg("loading")); }
        }
        List<string> forms = [], files = [];
        try
        {
            forms = [.. (await this._page.Locator("form").EvaluateAllAsync<string[]>(FormNamesJs, MaxInputs).ConfigureAwait(false)).Take(MaxInputs).Select(n => PageTree.Slug(n) is { Length: > 0 } s ? s : "form")];
            files = [.. (await this._page.Locator("input[type=file]").EvaluateAllAsync<string[]>(FileNamesJs, MaxInputs).ConfigureAwait(false)).Take(MaxInputs).Select(l => Cut(l, 200))];
        }
        catch (PlaywrightException) { }
        var tree = new PageTree(PageTree.Parse(yaml), this._options.MaxElements) { Forms = ConnectorCommon.Unique(forms) };
        tree.AddFiles(files);
        await this.MarkPasswordsAsync(tree).ConfigureAwait(false);
        return tree;
    }

    private const string FormNamesJs = """
        (fs, max) => fs.slice(0, max).map(f => (f.getAttribute('aria-label')
          || (f.getAttribute('aria-labelledby') || '').split(/\s+/).map(i => (document.getElementById(i) || {}).innerText || '').join(' ').trim()
          || f.getAttribute('name') || f.id || '').slice(0, 200))
        """;

    // The text of a field's label, without the text of controls inside it (such as a select's options).
    private const string LabelOf = """
        const labelOf = e => { const l = e.labels && e.labels[0]; if (!l) return ''; const c = l.cloneNode(true);
          c.querySelectorAll('input,select,textarea,button').forEach(x => x.remove()); return c.textContent.trim().replace(/\s+/g, ' '); };
        """;

    private const string FileNamesJs = "(els, max) => { " + LabelOf + """
        return els.slice(0, max).map(e => (labelOf(e) || e.getAttribute('aria-label') || e.name || e.id || '').trim().slice(0, 200)); }
        """;

    /// <summary>
    /// Marks the elements that are password fields, whose values are never shown.
    /// </summary>
    private async Task MarkPasswordsAsync(PageTree tree)
    {
        try
        {
            var fields = this._page.Locator("input[type=password]");
            int n = Math.Min(await fields.CountAsync().ConfigureAwait(false), MaxInputs);
            for (int i = 0; i < n; i++)
            {
                var node = PageTree.Parse(await fields.Nth(i).AriaSnapshotAsync(new() { Timeout = ReadMs }).ConfigureAwait(false)).FirstOrDefault();
                if (node == null)
                {
                    continue; // The field is hidden.
                }

                var same = tree.Elements.Where(e => e.Role == node.Role && e.Name == (node.Name ?? "")).ToList();
                if (same.Count == 1) { same[0].Password = true; continue; }
                var types = await this.ByRole(node.Role, node.Name ?? "").EvaluateAllAsync<string[]>("els => els.map(e => (e.type || '').toLowerCase())").ConfigureAwait(false);
                foreach (var e in same)
                {
                    if (e.Nth < types.Length && types[e.Nth] == "password")
                    {
                        e.Password = true;
                    }
                }
            }
        }
        catch (Exception e) when (e is PlaywrightException or TimeoutException) { }
    }

    private ILocator ByRole(string role, string name) =>
        this._page.GetByRole(Enum.Parse<AriaRole>(role, ignoreCase: true), new() { Name = name, Exact = true });

    private ILocator Locate(PageElement e) => e.FileIndex is int i ? this._page.Locator("input[type=file]").Nth(i) : this.ByRole(e.Role, e.Name).Nth(e.Nth);

    private async Task<ILocator> PresentAsync(PageElement e)
    {
        var loc = this.Locate(e);
        if (await loc.CountAsync().ConfigureAwait(false) == 0)
        {
            throw new MountSourceException(Msg("gone"));
        }

        return loc;
    }

    private ILocator Form(int index) => this._page.Locator("form").Nth(index);

    // ---------- reading ----------

    /// <inheritdoc/>
    public async Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken)
    {
        await this._ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[] data;
        try { data = await this.ReadFileAsync(path, this._tree).WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception e) when (e is PlaywrightException or System.TimeoutException) { throw new MountSourceException(Safe(e)); }
        return data.Length > maxBytes ? throw new MountSourceException(Msg("tooLarge")) : data;
    }

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s.Length == 0 || s.EndsWith('\n') ? s : s + "\n");

    private async Task<byte[]> ReadFileAsync(string path, PageTree t)
    {
        switch (path)
        {
            case "/url": return Text(this._page.Url);
            case "/title": return Text(Cut(await this._page.TitleAsync().WaitAsync(TimeSpan.FromMilliseconds(ReadMs)).ConfigureAwait(false), PageTree.MaxName));
            case "/status": return Text(await this.StatusAsync().ConfigureAwait(false));
            case "/text.md": return Text(await this.MarkdownAsync().ConfigureAwait(false));
            case "/tree.txt": return Text(t.Render(this._options.MaxTextBytes));
            case "/screenshot.png":
                var png = await this._page.ScreenshotAsync(new() { Type = ScreenshotType.Png, Timeout = Ms(this._options.ActionTimeout), Animations = ScreenshotAnimations.Disabled }).ConfigureAwait(false);
                return png.Length > this._options.MaxScreenshotBytes ? throw new MountSourceException(Msg("tooLarge")) : png;
            case "/dialog":
                lock (this._lock)
                {
                    return Text((this._dialog ?? "") + (this._answer != null ? $"next: {this._answer}\n" : ""));
                }

            case "/back" or "/forward" or "/reload": return [];
        }
        var parts = path.Split('/');
        if (parts.Length == 4 && parts[1] == "elements" && t.ByDir.TryGetValue(parts[2], out var e) && ElementFiles(e).Contains(parts[3]))
        {
            return Text(await this.ElementFileAsync(e, parts[3]).ConfigureAwait(false));
        }

        if (parts.Length == 4 && parts[1] == "forms" && t.Forms.IndexOf(parts[2]) is >= 0 and var form)
        {
            if (parts[3] == "submit")
            {
                return [];
            }

            if (parts[3] == "fields.json")
            {
                var o = new JsonObject();
                foreach (var f in await this.FieldsAsync(form).ConfigureAwait(false))
                {
                    o[f.Key] = f.Value.ValueKind == JsonValueKind.True ? true : f.Value.ValueKind == JsonValueKind.False ? false : Cut(f.Value.ToString(), this._options.MaxValueLength);
                }

                return Text(o.ToJsonString(new JsonSerializerOptions(PageTree.Json.Options) { WriteIndented = true }));
            }
        }
        throw new MountSourceException(Msg("noFile"));
    }

    private async Task<string> ElementFileAsync(PageElement e, string file)
    {
        switch (file)
        {
            case "role": return e.Role;
            case "name": return e.Name;
            case "click" or "press" or "upload": return "";
            case "disabled": return await this.Locate(e).IsDisabledAsync(new() { Timeout = ReadMs }).ConfigureAwait(false) ? "1" : "0";
        }
        var info = await this.Locate(e).EvaluateAsync<JsonElement>(InfoJs, this._options.MaxValueLength, new() { Timeout = ReadMs }).ConfigureAwait(false);
        // The limits are applied here again: the script runs beside the page's, which can replace what it calls (String.prototype.slice).
        return Cut(file switch
        {
            "options" => string.Join("\n", info.GetProperty("options") is { ValueKind: JsonValueKind.Array } a
                ? a.EnumerateArray().Select(x => x.GetString() ?? "") : this._tree.OptionsOf(e.Node)),
            "checked" => info.GetProperty("checked").GetBoolean() ? "1" : "0",
            "focused" => info.GetProperty("focused").GetBoolean() ? "1" : "0",
            "value" => (e.Password && info.GetProperty("value").GetString() is { Length: > 0 }) ? "********" : info.GetProperty("value").GetString() ?? "",
            "href" => info.GetProperty("href").GetString() ?? "",
            _ => info.GetProperty("description").GetString() ?? "",
        }, this._options.MaxValueLength);
    }

    // What an element says about itself, in one call.
    private const string InfoJs = """
        (e, max) => {
          const t = (e.type || '').toLowerCase(), role = e.getAttribute('role');
          let value;
          if (e.tagName === 'SELECT') value = Array.from(e.selectedOptions).map(o => o.label).join('\n');
          else if (t === 'password') value = e.value ? '********' : '';
          else if (t === 'file') value = Array.from(e.files || []).map(f => f.name).join('\n');
          else if (e.tagName === 'INPUT' || e.tagName === 'TEXTAREA') value = String(e.value);
          else if (role === 'listbox') value = Array.from(e.querySelectorAll('[aria-selected=true]')).map(o => o.textContent.trim()).join('\n');
          else if (e.isContentEditable) value = e.innerText;
          else value = e.getAttribute('aria-valuetext') ?? e.getAttribute('aria-valuenow') ?? (e.textContent || '').trim();
          let description = e.getAttribute('aria-description') || '';
          const ids = e.getAttribute('aria-describedby');
          if (!description && ids) description = ids.split(/\s+/).map(i => (document.getElementById(i) || {}).innerText || '').join(' ').trim();
          if (!description) description = e.title || '';
          const checked = (t === 'checkbox' || t === 'radio') ? e.checked : e.getAttribute('aria-checked') === 'true';
          const options = e.tagName === 'SELECT' ? Array.from(e.options).slice(0, 1000).map(o => o.label) : null;
          return { value: value.slice(0, max), description: description.slice(0, 1000), checked, focused: e === document.activeElement,
                   href: e.href ? String(e.href) : (e.getAttribute('href') || ''), options };
        }
        """;

    private async Task<string> StatusAsync()
    {
        string state;
        try { state = await this._page.EvaluateAsync<string>("() => document.readyState").WaitAsync(TimeSpan.FromMilliseconds(ReadMs)).ConfigureAwait(false); }
        catch (Exception e) when (e is PlaywrightException or System.TimeoutException) { state = "busy"; }
        var sb = new StringBuilder();
        lock (this._lock)
        {
            sb.Append("http: ").Append(this._status?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('\n');
            sb.Append("state: ").Append(state).Append('\n');
            sb.Append("last: ").Append(this._lastError ?? "ok").Append('\n');
            foreach (var n in this._notes)
            {
                sb.Append("note: ").Append(n).Append('\n');
            }

            foreach (var (url, why) in this._refused)
            {
                sb.Append("refused: ").Append(url).Append(": ").Append(why).Append('\n');
            }
        }
        return sb.ToString();
    }

    private async Task<string> MarkdownAsync()
    {
        var html = await this._page.EvaluateAsync<string>(PageHtmlJs, MaxHtmlChars).WaitAsync(this._options.ActionTimeout).ConfigureAwait(false);
        html = Cut(html, MaxHtmlChars);
        string md;
        try { md = MarkdownConverter.ToMarkdown(Encoding.UTF8.GetBytes(html), "page.html"); }
        catch (ShellException) { md = ""; }
        var bytes = Encoding.UTF8.GetBytes(md);
        if (bytes.Length <= this._options.MaxTextBytes)
        {
            return md;
        }

        int n = this._options.MaxTextBytes;
        while (n > 0 && (bytes[n] & 0xC0) == 0x80)
        {
            n--;
        }

        return Encoding.UTF8.GetString(bytes, 0, n) + "\n[the rest of the page is left out]\n";
    }

    // The page as HTML for text.md, with only what the converter reads: no script, style, svg, head or nav (it skips those),
    // and of the attributes only href, src, alt and start, minus inline data (base64 images) and script links. A big page's
    // HTML is mostly what this leaves out.
    private const string PageHtmlJs = """
        max => {
          const skip = new Set(['script', 'style', 'noscript', 'template', 'head', 'nav', 'svg', 'iframe']), keep = ['href', 'src', 'alt', 'start'];
          const empty = new Set(['area', 'base', 'br', 'col', 'embed', 'hr', 'img', 'input', 'link', 'meta', 'source', 'track', 'wbr']);
          const out = [], stack = document.documentElement ? [[document.documentElement, false]] : [];
          let size = 0;
          const put = s => { out.push(s); size += s.length; };
          while (stack.length && size < max) {
            const [node, close] = stack.pop();
            if (close) { put('</' + node.localName + '>'); continue; }
            if (node.nodeType === 3) { put(node.data.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')); continue; }
            if (node.nodeType !== 1 || skip.has(node.localName)) continue;
            let tag = '<' + node.localName;
            for (const a of keep) { const v = node.getAttribute(a); if (v !== null && !/^\s*(data|blob|javascript):/i.test(v)) tag += ' ' + a + '="' + v.replace(/&/g, '&amp;').replace(/"/g, '&quot;') + '"'; }
            put(tag + '>');
            if (empty.has(node.localName)) continue;
            stack.push([node, true]);
            for (let c = node.lastChild; c; c = c.previousSibling) stack.push([c, false]);
          }
          return out.join('').slice(0, max);
        }
        """;

    /// <summary>
    /// Gets a form's fields as the page shows them: the label (made unique), the index among the form's inputs, the type, and
    /// the value (hidden for a password).
    /// </summary>
    private async Task<List<(string Key, int Index, string Type, JsonElement Value)>> FieldsAsync(int form)
    {
        var raw = await this.Form(form).EvaluateAsync<JsonElement>(FieldsJs, this._options.MaxValueLength, new() { Timeout = ReadMs }).ConfigureAwait(false);
        var items = raw.EnumerateArray().Take(500).ToList();
        var keys = ConnectorCommon.Unique(items.Select(i => i.GetProperty("label").GetString() is { Length: > 0 } l ? Cut(l, 200) : "field"));
        return [.. items.Select((i, k) => (keys[k], i.GetProperty("k").GetInt32(), i.GetProperty("type").GetString() ?? "", i.GetProperty("v")))];
    }

    private const string FieldsJs = "(f, max) => { " + LabelOf + """
          const out = [];
          Array.from(f.querySelectorAll('input,select,textarea')).forEach((e, k) => {
            const t = e.tagName === 'SELECT' ? 'select' : e.tagName === 'TEXTAREA' ? 'textarea' : (e.type || 'text').toLowerCase();
            if (['hidden', 'submit', 'button', 'reset', 'image'].includes(t) || out.length >= 500) return;
            const label = (labelOf(e) || e.getAttribute('aria-label') || e.placeholder || e.name || e.id || t);
            let v;
            if (t === 'checkbox' || t === 'radio') v = e.checked;
            else if (t === 'select') v = Array.from(e.selectedOptions).map(o => o.label).join('\n');
            else if (t === 'file') v = Array.from(e.files || []).map(x => x.name).join('\n');
            else if (t === 'password') v = e.value ? '********' : '';
            else v = String(e.value).slice(0, max);
            out.push({ k, label: label.trim().replace(/\s+/g, ' ').slice(0, 200), type: t, v });
          });
          return out;
        }
        """;

    // ---------- writing: actions ----------

    /// <inheritdoc/>
    public async Task<string> WriteAsync(string path, byte[] data, string? expectedVersion, CancellationToken cancellationToken)
    {
        await this._ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var t = this._tree;
        var parts = path.Split('/');
        var text = Encoding.UTF8.GetString(data);
        var line = text.TrimEnd('\n', '\r');
        Func<Task>? action = null;
        string? dir = null;
        string[] writable = [];
        if (parts.Length == 2)
        {
            (dir, writable) = ("/", s_rootWritable);
            action = parts[1] switch
            {
                "url" => () => this.GoAsync(line),
                "back" => async () => { this._agentNav = 1; if (await this._page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit, Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false) == null) { this.Note(Msg("noBack")); } }
                ,
                "forward" => async () => { this._agentNav = 1; if (await this._page.GoForwardAsync(new() { WaitUntil = WaitUntilState.Commit, Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false) == null) { this.Note(Msg("noForward")); } }
                ,
                "reload" => () => { this._agentNav = 1; return this._page.ReloadAsync(new() { WaitUntil = WaitUntilState.Commit, Timeout = Ms(this._options.ActionTimeout) }); }
                ,
                _ => null,
            };
            if (parts[1] == "dialog")
            {
                if (line is not ("accept" or "dismiss") && !line.StartsWith("accept ", StringComparison.Ordinal))
                {
                    throw new MountSourceException(Msg("dialogWord"));
                }

                lock (this._lock)
                {
                    this._answer = Cut(line, this._options.MaxValueLength);
                }

                return "";
            }
        }
        else if (parts.Length >= 4 && parts[1] == "elements" && t.ByDir.TryGetValue(parts[2], out var e))
        {
            (dir, writable) = ($"elements/{e.Dir}", [.. ElementFiles(e).Where(s_elementWritable.Contains), .. e.File ? ["upload/"] : Array.Empty<string>()]);
            if (parts.Length == 5 && parts[3] == "upload" && e.File)
            {
                action = () => this.UploadAsync(e, parts[4], data);
            }
            else if (parts.Length == 4 && ElementFiles(e).Contains(parts[3]))
            {
                action = parts[3] switch
                {
                    "click" => async () => await (await this.PresentAsync(e).ConfigureAwait(false)).ClickAsync(new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false),
                    "value" => () => this.SetValueAsync(e, text.EndsWith('\n') ? text[..^1] : text),
                    "checked" => async () => await (await this.PresentAsync(e).ConfigureAwait(false)).SetCheckedAsync(Bool(line) ?? throw new MountSourceException(Msg("checkedWord")), new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false),
                    "press" => () => this.PressAsync(e, line),
                    _ => null,
                };
            }
        }
        else if (parts.Length == 4 && parts[1] == "forms" && t.Forms.IndexOf(parts[2]) is >= 0 and var form)
        {
            (dir, writable) = ($"forms/{parts[2]}", ["fields.json", "submit"]);
            action = parts[3] switch { "fields.json" => () => this.FillAsync(form, data), "submit" => () => this.SubmitAsync(form), _ => null };
        }
        if (action == null)
        {
            int slash = path.LastIndexOf('/');
            bool exists = dir != null && Children(slash == 0 ? "/" : path[..slash], t)?.Any(k => k.Name == parts[^1]) == true;
            throw new MountSourceException(exists ? Msg("readOnly", ("file", parts[^1]), ("writable", string.Join(", ", writable))) : Msg("noFile"));
        }
        await this.ActAsync(action, cancellationToken).ConfigureAwait(false);
        return "";
    }

    /// <summary>
    /// Does one action, then waits for the page to settle.
    /// </summary>
    /// <remarks>
    /// Settling means the page's requests stop (a navigation the action started loads) within the time limits, and a window it
    /// opened is shown here instead. Errors become text the agent may see.
    /// </remarks>
    private async Task ActAsync(Func<Task> action, CancellationToken cancellationToken) => await this.GatedAsync(async () =>
    {
        lock (this._lock) { this._refused.Clear(); this._notes.Clear(); this._lastError = this._navRefused = null; this._epoch++; this._inflight = 0; this._navPending = false; this._agentNav = 0; }
        this._treeVersion = null; // The next look reads the page again, whatever its version says.
        this._web.BeginCall(); // The policy's per-call request limit counts one action.
        try
        {
            await action().ConfigureAwait(false);
            this._agentNav = 0;
            await this.SettleAsync().ConfigureAwait(false);
            await this.PopupAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is PlaywrightException or TimeoutException or MountSourceException)
        {
            var why = e is MountSourceException m ? m.Message : Safe(e);
            lock (this._lock) { why = this._navRefused ?? why; this._lastError = why; }
            throw new MountSourceException(why);
        }
        return true;
    }, 3 * this._options.ActionTimeout + 2 * this._options.SettleTimeout, cancellationToken).ConfigureAwait(false); // The action, its settling and a window's page.

    private async Task SettleAsync()
    {
        var start = DateTime.UtcNow;
        await Task.Delay(100).ConfigureAwait(false); // A submit or a script schedules its request a moment later.
        while (true)
        {
            var now = DateTime.UtcNow;
            bool quiet = Interlocked.CompareExchange(ref this._inflight, 0, 0) == 0 && now - new DateTime(Interlocked.Read(ref this._activity), DateTimeKind.Utc) >= s_quiet && !this._navPending;
            if (quiet)
            {
                return;
            }

            if (now - start >= (this._navPending ? this._options.ActionTimeout : this._options.SettleTimeout)) { if (this._navPending) { this.Note(Msg("loading")); } return; }
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private async Task PopupAsync()
    {
        IPage? popup;
        lock (this._lock) { popup = this._popup; this._popup = null; }
        if (popup == null || popup.IsClosed) // A window that closed itself is not shown.
        {
            return;
        }

        try { await popup.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = Ms(this._options.SettleTimeout) }).ConfigureAwait(false); }
        catch (Exception e) when (e is PlaywrightException or TimeoutException) { }
        var url = popup.Url;
        try { await popup.CloseAsync().ConfigureAwait(false); } catch (PlaywrightException) { }
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        this.Note(Msg("popup", ("url", Cut(url, 300))));
        await this.GoAsync(url, agent: false).ConfigureAwait(false);
        await this.SettleAsync().ConfigureAwait(false);
    }

    private async Task GoAsync(string url, bool agent = true)
    {
        if (!url.Contains("://", StringComparison.Ordinal))
        {
            throw new MountSourceException(Msg("fullUrl"));
        }

        try { WebUrl.Parse(url); }
        catch (WebFailure f) { throw new MountSourceException(Why(f)); }
        this._agentNav = agent ? 1 : 0;
        await this._page.GotoAsync(url, new() { WaitUntil = WaitUntilState.Commit, Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
    }

    private async Task SetValueAsync(PageElement e, string value)
    {
        if (value.Length > this._options.MaxValueLength)
        {
            throw new MountSourceException(Msg("tooLong", ("limit", this._options.MaxValueLength)));
        }

        var loc = await this.PresentAsync(e).ConfigureAwait(false);
        var kind = await loc.EvaluateAsync<string>("e => [e.tagName, (e.type || '').toLowerCase(), e.isContentEditable ? 'editable' : ''].join(' ')", null, new() { Timeout = ReadMs }).ConfigureAwait(false);
        var k = kind.Split(' ');
        if (k[0] == "SELECT")
        {
            await this.SelectAsync(loc, value).ConfigureAwait(false);
        }
        else if (k[1] == "file")
        {
            throw new MountSourceException(Msg("useUpload", ("dir", e.Dir)));
        }
        else if (k[1] == "range")
        {
            await loc.EvaluateAsync("(e, v) => { e.value = v; e.dispatchEvent(new Event('input', { bubbles: true })); e.dispatchEvent(new Event('change', { bubbles: true })); }", value).ConfigureAwait(false);
        }
        else if (k[0] is "INPUT" or "TEXTAREA" || k[2] == "editable")
        {
            await loc.FillAsync(value, new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
        }
        else if (e.Role == "listbox")
        {
            var option = loc.GetByRole(AriaRole.Option, new() { Name = value, Exact = true });
            if (await option.CountAsync().ConfigureAwait(false) == 0)
            {
                throw new MountSourceException(Msg("noOption", ("value", Cut(value, 100)), ("options", Cut(string.Join(", ", this._tree.OptionsOf(e.Node)), 300))));
            }

            await option.First.ClickAsync(new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
        }
        else
        {
            throw new MountSourceException(Msg("noText"));
        }
    }

    /// <summary>
    /// Chooses options of a select by label (or value), one per line. An unknown one is refused before anything changes.
    /// </summary>
    private async Task SelectAsync(ILocator select, string value)
    {
        var options = await select.EvaluateAsync<string[][]>("e => Array.from(e.options).map(o => [o.label, o.value])", null, new() { Timeout = ReadMs }).ConfigureAwait(false);
        var chosen = new List<SelectOptionValue>();
        foreach (var want in value.Split('\n'))
        {
            var hit = options.FirstOrDefault(o => o[0] == want) ?? options.FirstOrDefault(o => o[1] == want)
                ?? throw new MountSourceException(Msg("noOption", ("value", Cut(want, 100)), ("options", Cut(string.Join(", ", options.Select(o => o[0])), 300))));
            chosen.Add(new SelectOptionValue { Value = hit[1] });
        }
        await select.SelectOptionAsync(chosen, new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
    }

    private async Task PressAsync(PageElement e, string keys)
    {
        var list = keys.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var key in list)
        {
            if (key.Length is 0 or > 40 || list.Length > 20 || key.Any(c => char.IsControl(c)) || (key.Length > 1 && key.Contains(' ')))
            {
                throw new MountSourceException(Msg("key", ("key", Cut(key, 40))));
            }
        }

        var loc = await this.PresentAsync(e).ConfigureAwait(false);
        foreach (var key in list)
        {
            await loc.PressAsync(key, new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
        }
    }

    private async Task UploadAsync(PageElement e, string name, byte[] data)
    {
        if (data.Length > this._options.MaxUploadBytes)
        {
            throw new MountSourceException(Msg("uploadTooLarge", ("limit", this._options.MaxUploadBytes)));
        }

        var loc = await this.PresentAsync(e).ConfigureAwait(false);
        // shortcut: each file written replaces the one before, so a multiple-file field gets the last; collect them when someone asks for it.
        await loc.SetInputFilesAsync(new FilePayload { Name = name, MimeType = Mime(name), Buffer = data }, new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
    }

    private static string Mime(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".txt" or ".md" => "text/plain",
        ".csv" => "text/csv",
        ".json" => "application/json",
        ".html" or ".htm" => "text/html",
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".zip" => "application/zip",
        _ => "application/octet-stream",
    };

    /// <summary>
    /// Fills a form from a JSON object of field labels and values. Every name is checked before anything is filled.
    /// </summary>
    private async Task FillAsync(int form, byte[] data)
    {
        if (data.Length > MaxFieldsJson)
        {
            throw new MountSourceException(Msg("fieldsJson"));
        }

        JsonObject values;
        try { values = JsonNode.Parse(data, documentOptions: new() { MaxDepth = 8 }) as JsonObject ?? throw new MountSourceException(Msg("fieldsJson")); }
        catch (JsonException) { throw new MountSourceException(Msg("fieldsJson")); }
        var fields = await this.FieldsAsync(form).ConfigureAwait(false);
        var todo = new List<((string Key, int Index, string Type, JsonElement Value) Field, JsonNode? Value)>();
        foreach (var (key, value) in values)
        {
            var f = fields.FirstOrDefault(x => x.Key == key);
            if (f.Key == null)
            {
                f = fields.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)); // For example, "Password" for a field labelled "password".
            }

            if (f.Key == null)
            {
                throw new MountSourceException(Msg("noField", ("field", Cut(key, 100)), ("fields", Cut(string.Join(", ", fields.Select(x => x.Key)), 300))));
            }

            if (f.Type == "file")
            {
                throw new MountSourceException(Msg("useUpload", ("dir", "file-...")));
            }

            todo.Add((f, value));
        }
        foreach (var (f, value) in todo)
        {
            var loc = this.Form(form).Locator("input,select,textarea").Nth(f.Index);
            var s = value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : value?.ToJsonString() ?? "";
            if (f.Type is "checkbox" or "radio")
            {
                await loc.SetCheckedAsync(Bool(s) ?? throw new MountSourceException(Msg("fieldBool", ("field", Cut(f.Key, 100)))), new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
            }
            else if (f.Type == "select")
            {
                await this.SelectAsync(loc, s).ConfigureAwait(false);
            }
            else if (s.Length > this._options.MaxValueLength)
            {
                throw new MountSourceException(Msg("tooLong", ("limit", this._options.MaxValueLength)));
            }
            else
            {
                await loc.FillAsync(s, new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
            }
        }
    }

    private async Task SubmitAsync(int form)
    {
        var problems = await this.Form(form).EvaluateAsync<string[]>("f => { " + LabelOf + """
            return Array.from(f.elements).filter(e => e.willValidate && !e.checkValidity()).slice(0, 10)
              .map(e => (labelOf(e) || e.getAttribute('aria-label') || e.name || e.type).trim() + ': ' + e.validationMessage); }
            """, null, new() { Timeout = ReadMs }).ConfigureAwait(false);
        if (problems.Length > 0)
        {
            throw new MountSourceException(Msg("incomplete", ("problems", Cut(string.Join("; ", problems), 500))));
        }

        await this.Form(form).EvaluateAsync("f => f.requestSubmit ? f.requestSubmit() : f.submit()", null, new() { Timeout = Ms(this._options.ActionTimeout) }).ConfigureAwait(false);
    }

    private static bool? Bool(string s) => s.Trim().ToLowerInvariant() switch { "1" or "true" or "on" or "yes" => true, "0" or "false" or "off" or "no" or "" => false, _ => null };

    private async Task AnswerAsync(IDialog d)
    {
        string? answer;
        lock (this._lock) { answer = this._answer; this._answer = null; }
        bool accept = d.Type == "beforeunload" || answer?.StartsWith("accept", StringComparison.Ordinal) == true; // Leaving a page is never held up.
        lock (this._lock)
        {
            this._dialog = $"{d.Type}: {Cut(d.Message, 1000)}\n{(accept ? "accepted" : "dismissed")}\n";
        }

        try
        {
            if (accept)
            {
                await d.AcceptAsync(answer is { Length: > 7 } ? answer[7..] : null).ConfigureAwait(false);
            }
            else
            {
                await d.DismissAsync().ConfigureAwait(false);
            }
        }
        catch (PlaywrightException) { }
    }

    // ---------- the page's requests ----------

    /// <summary>
    /// Handles every request of the browser context: Topwater's web session checks and sends it (the policy, its limits, the
    /// connection pinned to an address it checked), and the answer is handed to the browser.
    /// </summary>
    /// <remarks>
    /// A refused request is aborted and shown in status.
    /// </remarks>
    private async Task RouteAsync(IRoute route)
    {
        var req = route.Request;
        if (!req.IsNavigationRequest && this._options.SkippedResourceTypes.Contains(req.ResourceType))
        {
            // Answered here, not refused: nothing is sent or counted, and status doesn't list it.
            try
            {
                if (req.ResourceType == "image")
                {
                    await route.FulfillAsync(new() { Status = 200, ContentType = "image/gif", BodyBytes = s_blankGif }).ConfigureAwait(false);
                }
                else
                {
                    await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
                }
            }
            catch (PlaywrightException) { }
            return;
        }
        bool nav = req.IsNavigationRequest, main = false;
        try { main = nav && req.Frame == this._page.MainFrame; } catch (PlaywrightException) { }
        int epoch = this._epoch;
        Interlocked.Increment(ref this._inflight);
        Interlocked.Exchange(ref this._activity, DateTime.UtcNow.Ticks);
        if (main)
        {
            this._navPending = true;
        }

        try
        {
            WebUrl url;
            try { url = WebUrl.Parse(req.Url); }
            catch (WebFailure f) { await this.RefuseAsync(route, req.Url, Why(f), main, "blockedbyclient").ConfigureAwait(false); return; }
            var headers = new List<KeyValuePair<string, string>>();
            foreach (var (k, v) in await req.AllHeadersAsync().ConfigureAwait(false))
            {
                if (!k.StartsWith(':') && !s_droppedRequestHeaders.Contains(k))
                {
                    headers.Add(new(k, v));
                }
            }

            headers.Add(new("accept-encoding", "gzip, deflate")); // The encodings decoded below, within the policy's size limit.
            // A script, style or image anyone may keep is served from the cache, after the policy's check, without a request.
            // Nothing that a cookie or the policy's credential could have made personal is kept.
            string? cacheKey = !nav && req.Method == "GET" && ResponseCache.Types.Contains(req.ResourceType) && this._web.CredentialFor(url) == null
                && !headers.Any(h => h.Key.Equals("cookie", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                ? url.ToString() : null;
            if (cacheKey != null)
            {
                try { this._web.Check(url, req.Method); }
                catch (WebFailure f) { await this.RefuseAsync(route, req.Url, Why(f), main, Code(f)).ConfigureAwait(false); return; }
                if (this._cache.Get(cacheKey) is { } hit) { await route.FulfillAsync(new() { Status = hit.Status, Headers = hit.Headers, BodyBytes = hit.Body }).ConfigureAwait(false); return; }
            }
            // The policy's credential goes only with a page the agent opened, the same-site redirects of a request that had it,
            // and what a page of that same site asks for. Who asks is read from the Referer, which the browser sets and a page
            // can only drop, not point at another site; a frame's URL is not enough, since another site's page can navigate a
            // frame or window it opened (a form's target, a location) and so send the credential with its own request.
            bool credential = main && Interlocked.Exchange(ref this._agentNav, 0) == 1 || nav && this.TakeGrant(url) || SameOrigin(url, Header(headers, "referer"));
            WebResponse r;
            // While the page's own document is loading, Playwright can't look into the page at all, so a navigation gets the
            // action's time and is then aborted, whoever started it.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(this._life.Token);
            if (main)
            {
                stop.CancelAfter(this._options.ActionTimeout);
            }

            using var abort = main ? stop.Token.Register(() =>
            {
                this.Refused(req.Url, Msg("timedOut"));
                _ = route.AbortAsync("timedout").ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }) : default;
            try
            {
                // A navigation's redirect goes back to the page (below); a subresource's is followed here, with each hop checked.
                r = nav ? await this._web.SendAsync(url, req.Method, headers, req.PostDataBuffer, this._options.Policy.Timeout, stop.Token, credential).WaitAsync(stop.Token).ConfigureAwait(false)
                    : (await this._web.FetchAsync(url, req.Method, null, headers, req.PostDataBuffer, true, -1, this._options.Policy.Timeout, null, stop.Token, credential, credentialToOriginOnly: true).ConfigureAwait(false)).Response;
            }
            catch (WebFailure f) { await this.RefuseAsync(route, req.Url, Why(f), main, Code(f)).ConfigureAwait(false); return; }
            if (r.Truncated || r.Error != null) { await this.RefuseAsync(route, req.Url, Msg(r.Truncated ? "responseTooLarge" : "responseCut"), main, "failed").ConfigureAwait(false); return; }
            var body = r.Body;
            var encoding = r.Header("Content-Encoding")?.Trim().ToLowerInvariant();
            if (encoding is { Length: > 0 } and not "identity")
            {
                body = (encoding is "gzip" or "x-gzip" or "deflate" ? WebSession.Inflate(body, encoding != "deflate", this._options.Policy.MaxResponseBytes + 1) : null)!;
                if (body == null || body.Length > this._options.Policy.MaxResponseBytes) { await this.RefuseAsync(route, req.Url, Msg("encoding", ("encoding", Cut(encoding, 40))), main, "failed").ConfigureAwait(false); return; }
            }
            if (main)
            {
                lock (this._lock)
                {
                    this._status = r.Status;
                }
            }

            var fulfil = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in r.Headers.Where(h => !s_droppedResponseHeaders.Contains(h.Key)).GroupBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            {
                fulfil[g.Key] = string.Join(g.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase) ? "\n" : ", ", g.Select(h => h.Value));
            }

            if (nav && r.Status is 301 or 302 or 303 or 307 or 308 && r.Header("Location") is { Length: > 0 } location)
            {
                WebUrl next;
                try { next = url.Resolve(location); }
                catch (WebFailure f) { await this.RefuseAsync(route, location, Why(f), main, "blockedbyclient").ConfigureAwait(false); return; }
                // The browser follows a fulfilled redirect without routing it again, so the page is sent on to it instead. The
                // new request is routed (and checked) like any other, and cookies the redirect set are kept.
                // shortcut: a 307/308 POST arrives as a GET.
                // That page is of the redirecting site, so its request carries no Referer (which would pass for that site's own),
                // and the credential goes on only when this request had it and the next is on the same origin.
                if (credential && (next.Scheme, next.Host, next.Port) == (url.Scheme, url.Host, url.Port))
                {
                    this.Grant(next);
                }

                fulfil.Remove("location");
                fulfil["content-type"] = "text/html; charset=utf-8";
                fulfil["referrer-policy"] = "no-referrer";
                await route.FulfillAsync(new() { Status = 200, Headers = fulfil, Body = $"<!doctype html><meta http-equiv=\"refresh\" content=\"0; url={WebUtility.HtmlEncode(next.ToString())}\">" }).ConfigureAwait(false);
                return;
            }
            if (cacheKey != null && r.Url.ToString() == cacheKey)
            {
                this._cache.Put(cacheKey, r, fulfil, body);
            }

            await route.FulfillAsync(new() { Status = r.Status, Headers = fulfil, BodyBytes = body }).ConfigureAwait(false);
        }
        catch (PlaywrightException) { } // The page or the request went away meanwhile.
        catch (OperationCanceledException) { try { await route.AbortAsync("aborted").ConfigureAwait(false); } catch (PlaywrightException) { } }
        finally
        {
            this._web.TakeLog(); // The session keeps every exchange, bodies and all, for a shell's recording; the source records none.
            if (epoch == this._epoch)
            {
                Interlocked.Decrement(ref this._inflight); // A request an earlier action left behind no longer counts.
            }

            Interlocked.Exchange(ref this._activity, DateTime.UtcNow.Ticks);
        }
    }

    private static readonly byte[] s_blankGif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

    private static string Code(WebFailure f) => f.Kind switch
    {
        WebError.Resolve => "namenotresolved",
        WebError.Timeout => "timedout",
        WebError.Connect => "connectionrefused",
        WebError.Policy => "blockedbyclient",
        _ => "failed",
    };

    private static string? Header(List<KeyValuePair<string, string>> headers, string name) =>
        headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private void Grant(WebUrl next)
    {
        lock (this._lock)
        {
            if (this._grants.Count >= MaxGrants)
            {
                this._grants.Clear(); // Losing a grant only sends a request without the credential.
            }

            this._grants.Add(next.ToString());
        }
    }

    private bool TakeGrant(WebUrl url)
    {
        lock (this._lock)
        {
            return this._grants.Remove(url.ToString());
        }
    }

    private static bool SameOrigin(WebUrl url, string? other)
    {
        try { return other != null && WebUrl.Parse(other) is var o && (o.Scheme, o.Host, o.Port) == (url.Scheme, url.Host, url.Port); }
        catch (WebFailure) { return false; }
    }

    private async Task RefuseAsync(IRoute route, string url, string why, bool main, string code)
    {
        this.Refused(url, why);
        if (main)
        {
            lock (this._lock) { this._navRefused ??= why; this._navPending = false; }
        }

        await route.AbortAsync(code).ConfigureAwait(false);
    }

    private void Refused(string url, string why)
    {
        lock (this._lock)
        {
            if (this._refused.Count >= MaxKept)
            {
                this._refused.RemoveAt(0);
            }

            this._refused.Add((Cut(url, 300), why));
        }
    }

    private void Note(string note)
    {
        lock (this._lock)
        {
            if (this._notes.Count >= MaxKept)
            {
                this._notes.RemoveAt(0);
            }

            if (!this._notes.Contains(note))
            {
                this._notes.Add(note);
            }
        }
    }

    private static string Why(WebFailure f) => f.Blocked is { } why ? CommandSpec.Message("curl", "blocked", ("reason", why)) : f.Kind switch
    {
        WebError.Protocol => Msg("scheme", ("scheme", f.Host)),
        WebError.BadUrl or WebError.BadHostname => Msg("badUrl"),
        WebError.Resolve => Msg("resolve"),
        WebError.Connect => Msg("connect"),
        WebError.Timeout => Msg("requestTimedOut"),
        WebError.Tls => Msg("tls"),
        WebError.BadHeader => Msg("badHeader"),
        _ => Msg("failed"),
    };

    // ---------- helpers ----------

    /// <summary>
    /// Runs one browser operation at a time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The caller stops waiting at its token or at <paramref name="limit"/>. The gate stays closed until the operation really
    /// ends (each has its own timeout), so the next one never overlaps it.
    /// </para>
    /// <para>
    /// Some Playwright calls have no timeout and never end while the page's script never yields. Past its limit such an
    /// operation still holds the gate, and the next one fails at once instead of waiting out every call.
    /// </para>
    /// </remarks>
    private async Task<T> GatedAsync<T>(Func<Task<T>> run, TimeSpan limit, CancellationToken cancellationToken)
    {
        var left = new DateTime(Interlocked.Read(ref this._heldUntil), DateTimeKind.Utc) - DateTime.UtcNow;
        if (!await this._gate.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            throw new MountSourceException(Msg("busy"));
        }

        Interlocked.Exchange(ref this._heldUntil, (DateTime.UtcNow + limit).Ticks);
        Task<T> task;
        try { task = run(); }
        catch { this._gate.Release(); throw; }
        _ = task.ContinueWith(t => { _ = t.Exception; this._gate.Release(); }, TaskScheduler.Default);
        try { return await task.WaitAsync(limit, cancellationToken).ConfigureAwait(false); }
        catch (System.TimeoutException) { throw new MountSourceException(Msg("timedOut")); }
    }

    private static float Ms(TimeSpan t) => (float)Math.Max(1, t.TotalMilliseconds);

    private static string Cut(string? s, int max) => s is null ? "" : s.Length > max ? s[..max] : s;

    /// <summary>
    /// Gets what the agent may see of a browser error: a known kind, or Playwright's first line when it is plain words (never
    /// a path, a URL or a stack).
    /// </summary>
    private static string Safe(Exception e)
    {
        if (e is System.TimeoutException)
        {
            return Msg("timedOut");
        }

        if (NetError().Match(e.Message) is { Success: true } net)
        {
            return Msg("loadFailed", ("error", net.Value));
        }

        var first = Prefix().Replace(e.Message.Split('\n')[0], "").Trim();
        return first.Length is > 0 and <= 200 && Plain().IsMatch(first) ? first : Msg("browserFailed");
    }

    [GeneratedRegex(@"net::ERR_[A-Z_]+")]
    private static partial Regex NetError();
    [GeneratedRegex(@"^(\w+\.\w+: |Error: )+")]
    private static partial Regex Prefix();
    [GeneratedRegex(@"^[\p{L}\p{N} ,.'""<>()=_-]+$")]
    private static partial Regex Plain();
}

/// <summary>
/// Keeps responses to the page's GETs of scripts, style sheets, images and fonts that the site lets anyone keep, each by exact
/// URL for its max-age (a day at most).
/// </summary>
/// <remarks>
/// <para>
/// A response may be kept when it is a 200 with Cache-Control max-age, is not private, no-store or no-cache, has no Set-Cookie,
/// and varies at most by Accept-Encoding and User-Agent, which are the same for every request of the source.
/// </para>
/// <para>
/// The cache is bounded in bytes and entries, drops the oldest first, and is emptied when the source is disposed.
/// </para>
/// </remarks>
internal sealed class ResponseCache(long maxBytes, int maxEntries = 1000)
{
    internal static readonly HashSet<string> Types = ["script", "stylesheet", "image", "font"];

    internal sealed record Entry(string Url, int Status, Dictionary<string, string> Headers, byte[] Body, DateTime Until);

    private readonly Dictionary<string, LinkedListNode<Entry>> _byUrl = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _order = new(); // Oldest first.
    private long _bytes;

    public Entry? Get(string url)
    {
        lock (this._order)
        {
            if (!this._byUrl.TryGetValue(url, out var node))
            {
                return null;
            }

            if (node.Value.Until > DateTime.UtcNow)
            {
                return node.Value;
            }

            this.Remove(node);
            return null;
        }
    }

    public void Put(string url, WebResponse r, Dictionary<string, string> headers, byte[] body)
    {
        if (Lifetime(r) is not { } life || body.Length > maxBytes)
        {
            return;
        }

        lock (this._order)
        {
            if (this._byUrl.TryGetValue(url, out var old))
            {
                this.Remove(old);
            }

            while (this._order.Count > 0 && (this._bytes + body.Length > maxBytes || this._order.Count >= maxEntries))
            {
                this.Remove(this._order.First!);
            }

            this._byUrl[url] = this._order.AddLast(new Entry(url, r.Status, new(headers, StringComparer.OrdinalIgnoreCase), body, DateTime.UtcNow + life));
            this._bytes += body.Length;
        }
    }

    public void Clear()
    {
        lock (this._order) { this._byUrl.Clear(); this._order.Clear(); this._bytes = 0; }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        this._order.Remove(node);
        this._byUrl.Remove(node.Value.Url);
        this._bytes -= node.Value.Body.Length;
    }

    /// <summary>
    /// Gets how long a response may be kept, or <see langword="null"/> when it may not be kept.
    /// </summary>
    internal static TimeSpan? Lifetime(WebResponse r)
    {
        if (r.Status != 200 || r.Truncated || r.Error != null)
        {
            return null;
        }

        string Values(string name) => string.Join(",", r.Headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value)).ToLowerInvariant();
        if (r.Headers.Any(h => h.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (Values("vary").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(v => v is not ("accept-encoding" or "user-agent")))
        {
            return null;
        }

        long maxAge = 0;
        foreach (var d in Values("cache-control").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (d is "no-store" or "no-cache" or "private" || d.StartsWith("no-cache=", StringComparison.Ordinal) || d.StartsWith("private=", StringComparison.Ordinal))
            {
                return null;
            }

            if (d.StartsWith("max-age=", StringComparison.Ordinal) && long.TryParse(d.AsSpan(8).Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                maxAge = n;
            }
        }
        return maxAge > 0 ? TimeSpan.FromSeconds(Math.Min(maxAge, 86_400)) : null;
    }
}

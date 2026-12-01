// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Topwater.Browser.Tests;

/// <summary>
/// Tests the browser source (docs/browser.md) against a real Chromium, with every page served from memory.
/// </summary>
[Collection("browser")]
public sealed class BrowserTests(BrowserFixture fixture) : IAsyncLifetime
{
    private readonly List<IBrowserContext> _contexts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var c in this._contexts)
        {
            await c.CloseAsync();
        }
    }

    private static BrowserSourceOptions Options(Site site, int maxElements = 300, bool images = false, long cacheBytes = 20_000_000, Dictionary<string, Func<string>>? credentials = null) => new()
    {
        Policy = new WebPolicy { Domains = ["app.test", "cdn.test"], Methods = ["GET", "POST"], Handler = site, MaxRequestsPerCall = 100, Credentials = credentials ?? [] },
        ActionTimeout = TimeSpan.FromSeconds(5),
        MaxElements = maxElements,
        MaxTextBytes = 50_000,
        SkippedResourceTypes = images ? [] : ["image", "media", "font"],
        CacheBytes = cacheBytes,
    };

    private async Task<(Shell Shell, BrowserSource Source)> OpenAsync(Site site, string start = "https://app.test/", BrowserSourceOptions? options = null, ShellOptions? shell = null)
    {
        var context = await fixture.Browser.NewContextAsync(new() { AcceptDownloads = false, ServiceWorkers = ServiceWorkerPolicy.Block });
        this._contexts.Add(context);
        var source = new BrowserSource(await context.NewPageAsync(), options ?? Options(site));
        await source.OpenAsync(start);
        var sh = new Shell(shell ?? new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(60) });
        await sh.MountAsync("/web", source, MountMode.Live);
        return (sh, source);
    }

    private static async Task<string> OutAsync(Shell sh, string command)
    {
        var r = await sh.RunAsync(command);
        Assert.True(r.Stderr == "", $"{command}\n{r.Stderr}");
        return r.Stdout;
    }

    private const string Home = """
        <!doctype html><meta charset="utf-8"><title>Shop</title>
        <h1>Welcome to the shop</h1>
        <p>Fresh fish every day.</p>
        <img alt="A salmon" src="data:image/png;base64,iVBORw0KGgo=">
        <a href="/next">Next page</a>
        <form aria-label="Login" action="/login" method="post">
          <label>Email <input name="email" required></label>
          <label>Password <input name="password" type="password"></label>
          <label><input type="checkbox" name="remember"> Remember me</label>
          <label>Country <select name="country"><option>Norway</option><option>Sweden</option></select></label>
          <button>Sign in</button>
        </form>
        """;

    private static Site Shop() => new Site()
        .Page("https://app.test/", Home)
        .Page("https://app.test/next", "<title>Next</title><h1>The next page</h1><a href=\"/\">Home</a>")
        .On("https://app.test/login", async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var r = new HttpResponseMessage(HttpStatusCode.SeeOther);
            r.Headers.Location = new Uri("/account", UriKind.Relative);
            r.Headers.Add("Set-Cookie", $"who={Uri.EscapeDataString(body)}; Path=/");
            return r;
        })
        .On("https://app.test/account", req =>
        {
            var cookie = req.Headers.TryGetValues("Cookie", out var c) ? string.Join(";", c) : "";
            return Task.FromResult(Site.Html($"<title>Account</title><p id=who>{WebUtility.HtmlEncode(Uri.UnescapeDataString(cookie))}</p>"));
        });

    [ChromiumFact]
    public async Task ThePageIsATreeOfFilesAsync()
    {
        var (sh, _) = await this.OpenAsync(Shop());
        Assert.Equal("back\ndialog\nelements\nforms\nforward\nreload\nscreenshot.png\nstatus\ntext.md\ntitle\ntree.txt\nurl\n", await OutAsync(sh, "ls /web"));
        Assert.Equal("Shop\nhttps://app.test/\n", await OutAsync(sh, "cat /web/title /web/url"));
        Assert.Equal("button-sign-in\ncheckbox-remember-me\ncombobox-country\nlink-next-page\ntextbox-email\ntextbox-password\n", await OutAsync(sh, "ls /web/elements"));
        Assert.Equal("click\ndescription\ndisabled\nfocused\nname\npress\nrole\nvalue\n", await OutAsync(sh, "ls /web/elements/textbox-email"));
        Assert.Equal("link\nNext page\nhttps://app.test/next\n0\n", await OutAsync(sh, "cd /web/elements/link-next-page && cat role name href disabled"));
        Assert.Equal("Norway\nSweden\n", await OutAsync(sh, "cat /web/elements/combobox-country/options"));
        Assert.Equal("login\n", await OutAsync(sh, "ls /web/forms"));
        var tree = await OutAsync(sh, "cat /web/tree.txt");
        Assert.Contains("heading \"Welcome to the shop\" [level=1]\n", tree);
        Assert.Contains("button \"Sign in\"  -> elements/button-sign-in\n", tree);
        var md = await OutAsync(sh, "cat /web/text.md");
        Assert.Contains("Fresh fish every day.", md);
        Assert.Contains("A salmon", md);
        Assert.DoesNotContain("base64", md);
        Assert.Contains("http: 200\nstate: complete\nlast: ok\n", await OutAsync(sh, "cat /web/status"));
        Assert.Contains("PNG image data", await OutAsync(sh, "file /web/screenshot.png"));
    }

    [ChromiumFact]
    public async Task AClickNavigatesAndTheNextCommandSeesTheNewPageAsync()
    {
        var site = Shop();
        var (sh, _) = await this.OpenAsync(site);
        Assert.Equal("https://app.test/next\nNext\nlink-home\n", await OutAsync(sh, "echo 1 > /web/elements/link-next-page/click && cat /web/url /web/title && ls /web/elements"));
        Assert.Equal("https://app.test/\n", await OutAsync(sh, "echo > /web/back; cat /web/url"));
        Assert.Equal("https://app.test/next\n", await OutAsync(sh, "echo > /web/forward; cat /web/url"));
        int loads = site.Seen.Count(s => s == "GET https://app.test/next");
        Assert.Equal("https://app.test/next\n", await OutAsync(sh, "echo > /web/reload; cat /web/url"));
        Assert.Equal(loads + 1, site.Seen.Count(s => s == "GET https://app.test/next"));
        Assert.Equal("https://app.test/\n", await OutAsync(sh, "echo https://app.test/ > /web/url; cat /web/url"));
    }

    [ChromiumFact]
    public async Task ALoginFormFieldByFieldAsync()
    {
        var (sh, _) = await this.OpenAsync(Shop());
        var e = "/web/elements";
        Assert.Equal("a@b.c\n********\n", await OutAsync(sh, $"echo a@b.c > {e}/textbox-email/value && echo hunter2 > {e}/textbox-password/value && cat {e}/textbox-email/value {e}/textbox-password/value"));
        Assert.DoesNotContain("hunter2", await OutAsync(sh, "cat /web/tree.txt /web/forms/login/fields.json"));
        Assert.Equal("1\nSweden\n", await OutAsync(sh, $"echo 1 > {e}/checkbox-remember-me/checked; echo Sweden > {e}/combobox-country/value; cat {e}/checkbox-remember-me/checked {e}/combobox-country/value"));
        // The POST answers 303 with a cookie: the page follows it, and the cookie comes back.
        var r = await OutAsync(sh, $"echo 1 > {e}/button-sign-in/click && cat /web/url /web/title /web/text.md");
        Assert.StartsWith("https://app.test/account\nAccount\n", r);
        Assert.Contains("email=a%40b.c&password=hunter2&remember=on&country=Sweden", r);
        Assert.Contains("http: 200", await OutAsync(sh, "cat /web/status"));
    }

    [ChromiumFact]
    public async Task ALoginFormThroughFieldsJsonAsync()
    {
        var (sh, _) = await this.OpenAsync(Shop());
        var fields = JsonNode.Parse(await OutAsync(sh, "cat /web/forms/login/fields.json"))!.AsObject();
        Assert.Equal(["Email", "Password", "Remember me", "Country"], fields.Select(f => f.Key));
        Assert.Equal("Norway", fields["Country"]!.GetValue<string>());
        Assert.False(fields["Remember me"]!.GetValue<bool>());
        // A field the form doesn't have changes nothing.
        var bad = await sh.RunAsync("echo '{\"Email\": \"x\", \"Phone\": \"1\"}' > /web/forms/login/fields.json");
        Assert.Contains("Phone: no such field (the fields are Email, Password, Remember me, Country)", bad.Stderr);
        // A required field is left empty, and the submit says so.
        Assert.Contains("the form is not complete: Email: ", (await sh.RunAsync("echo > /web/forms/login/submit")).Stderr);
        var r = await OutAsync(sh, """echo '{"Email": "q@r.s", "Password": "pw", "Remember me": true, "Country": "Sweden"}' > /web/forms/login/fields.json && echo > /web/forms/login/submit && cat /web/title /web/text.md""");
        Assert.StartsWith("Account\n", r);
        Assert.Contains("email=q%40r.s&password=pw&remember=on&country=Sweden", r);
    }

    [ChromiumFact]
    public async Task KeysCheckboxesAndSelectsAsync()
    {
        var site = new Site().Page("https://app.test/", """
            <title>Keys</title>
            <input aria-label="Search" onkeydown="if (event.key === 'Enter') document.title = 'searched ' + this.value">
            <div role="switch" aria-checked="false" aria-label="Dark mode" tabindex="0" style="width: 40px; height: 20px" onclick="this.setAttribute('aria-checked', this.getAttribute('aria-checked') === 'true' ? 'false' : 'true')"></div>
            <input type="range" aria-label="Volume" min="0" max="100" value="30" oninput="document.getElementById('v').textContent = this.value"><span id="v">30</span>
            """);
        var (sh, _) = await this.OpenAsync(site);
        var e = "/web/elements";
        Assert.Equal("searched trout\n", await OutAsync(sh, $"echo trout > {e}/textbox-search/value && echo Enter > {e}/textbox-search/press && cat /web/title"));
        Assert.Equal("1\n", await OutAsync(sh, $"cat {e}/textbox-search/focused"));
        Assert.Equal("0\n1\n", await OutAsync(sh, $"cat {e}/switch-dark-mode/checked; echo 1 > {e}/switch-dark-mode/click; cat {e}/switch-dark-mode/checked"));
        Assert.Equal("70\n", await OutAsync(sh, $"echo 70 > {e}/slider-volume/value; cat {e}/slider-volume/value"));
        Assert.Contains("Volume", await OutAsync(sh, "cat /web/tree.txt"));
        Assert.Contains("ArrowNorth: not a key", (await sh.RunAsync($"printf 'Arrow North' > {e}/textbox-search/press")).Stderr.Replace("Arrow North", "ArrowNorth"));
    }

    [ChromiumFact]
    public async Task DialogsAreDismissedUnlessAcceptedAsync()
    {
        var site = new Site().Page("https://app.test/", """
            <title>Dialogs</title>
            <button onclick="document.getElementById('out').textContent = confirm('Delete the trout?') ? 'deleted' : 'kept'">Delete</button>
            <button onclick="document.getElementById('out').textContent = prompt('Your name?') || 'nobody'">Name</button>
            <p id="out">-</p>
            """);
        var (sh, _) = await this.OpenAsync(site);
        Assert.Equal("confirm: Delete the trout?\ndismissed\n", await OutAsync(sh, "echo 1 > /web/elements/button-delete/click; cat /web/dialog"));
        Assert.Contains("kept", await OutAsync(sh, "cat /web/text.md"));
        Assert.Equal("next: accept\n", await OutAsync(sh, "echo accept > /web/dialog; cat /web/dialog | tail -1"));
        Assert.Contains("deleted", await OutAsync(sh, "echo 1 > /web/elements/button-delete/click; cat /web/text.md"));
        Assert.Contains("Grant", await OutAsync(sh, "echo 'accept Grant' > /web/dialog; echo 1 > /web/elements/button-name/click; cat /web/text.md"));
        Assert.Contains("write accept, accept TEXT", (await sh.RunAsync("echo maybe > /web/dialog")).Stderr);
    }

    [ChromiumFact]
    public async Task AnUploadSendsAFileFromTheMachineAsync()
    {
        string? received = null;
        var site = new Site()
            .Page("https://app.test/", """
                <title>Upload</title>
                <form action="/upload" method="post" enctype="multipart/form-data" aria-label="Send">
                  <label for="cv">Resume</label><input id="cv" type="file" name="cv" style="display:none">
                  <button>Send</button>
                </form>
                """)
            .On("https://app.test/upload", async req =>
            {
                received = await req.Content!.ReadAsStringAsync();
                return Site.Html("<title>Got it</title>");
            });
        var (sh, _) = await this.OpenAsync(site);
        Assert.Contains("file-resume\n", await OutAsync(sh, "ls /web/elements"));
        Assert.Equal("cv.txt\n", await OutAsync(sh, "printf 'trout fisher' > /tmp/cv.txt && cp /tmp/cv.txt /web/elements/file-resume/upload/ && cat /web/forms/send/fields.json | grep -o 'cv.txt'"));
        Assert.Equal("Got it\n", await OutAsync(sh, "echo 1 > /web/elements/button-send/click; cat /web/title"));
        Assert.Contains("filename=\"cv.txt\"", received);
        Assert.Contains("trout fisher", received);
    }

    [ChromiumFact]
    public async Task TheTreeIsReadAgainAfterEveryActionWithStableNamesAsync()
    {
        var site = new Site().Page("https://app.test/", """
            <title>List</title>
            <ul id="l"><li>a <button onclick="out.textContent='first'">Delete</button></li><li>b <button onclick="out.textContent='second'">Delete</button></li></ul>
            <button onclick="const b = document.createElement('button'); b.textContent = 'Added'; document.body.append(b)">Add</button>
            <p id="out">-</p>
            """);
        var (sh, _) = await this.OpenAsync(site);
        Assert.Equal("button-add\nbutton-delete\nbutton-delete (2)\n", await OutAsync(sh, "ls /web/elements"));
        Assert.Equal("button-add\nbutton-added\nbutton-delete\nbutton-delete (2)\n", await OutAsync(sh, "echo 1 > /web/elements/button-add/click && ls /web/elements"));
        Assert.Contains("second", await OutAsync(sh, "echo 1 > '/web/elements/button-delete (2)/click' && cat /web/text.md"));
        Assert.Contains("first", await OutAsync(sh, "echo 1 > /web/elements/button-delete/click && cat /web/text.md"));
        Assert.Equal("Delete\n", await OutAsync(sh, "cat '/web/elements/button-delete (2)/name'"));
    }

    [ChromiumFact]
    public async Task ThePolicyRefusesWhatItDoesNotAllowAsync()
    {
        var site = Shop()
            .Page("https://app.test/mixed", """
                <title>Mixed</title><img src="https://evil.test/pixel.png"><img src="https://cdn.test/ok.png">
                <a href="file:///etc/passwd">Secrets</a><a href="/away">Away</a>
                <script>try { new WebSocket('wss://app.test/live') } catch (e) {}</script>
                """)
            .On("https://app.test/away", _ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://evil.test/landing");
                return Task.FromResult(r);
            });
        var (sh, _) = await this.OpenAsync(site, options: Options(site, images: true));
        var r = await sh.RunAsync("echo https://evil.test/ > /web/url");
        Assert.Contains("mount: /web/url: Blocked by the web policy: evil.test is not an allowed host (allowed: app.test, cdn.test)", r.Stderr);
        r = await sh.RunAsync("echo https://169.254.169.254/latest/meta-data/ > /web/url");
        Assert.Contains("mount: /web/url: Blocked by the web policy: 169.254.169.254 is a private or reserved address", r.Stderr);
        r = await sh.RunAsync("echo file:///etc/passwd > /web/url");
        Assert.Contains("mount: /web/url: only http and https may be loaded (file:)", r.Stderr);
        Assert.Equal("https://app.test/mixed\n", await OutAsync(sh, "echo https://app.test/mixed > /web/url; cat /web/url"));
        var status = await OutAsync(sh, "cat /web/status");
        Assert.Contains("refused: https://evil.test/pixel.png: Blocked by the web policy: evil.test is not an allowed host", status);
        Assert.Contains("refused: wss://app.test/live: WebSockets are not offered to the page", status);
        // Chromium itself won't open a local file from a web page; if it were asked to, the route would refuse the file: scheme.
        Assert.Equal("https://app.test/mixed\n", (await sh.RunAsync("echo 1 > /web/elements/link-secrets/click; cat /web/url")).Stdout);
        Assert.Contains("evil.test is not an allowed host", (await sh.RunAsync("echo https://app.test/mixed > /web/url; echo 1 > /web/elements/link-away/click; cat /web/status")).Stdout);
        Assert.Contains(site.Seen, s => s == "GET https://cdn.test/ok.png");
        Assert.DoesNotContain(site.Seen, s => s.Contains("evil.test") || s.Contains("169.254") || s.Contains("file:"));
    }

    [ChromiumFact]
    public async Task ReadOnlyFilesRefuseWritesAsync()
    {
        var (sh, _) = await this.OpenAsync(Shop());
        var r = await sh.RunAsync("echo x > /web/title; echo x > /web/elements/link-next-page/role; cat /web/title");
        Assert.Contains("mount: /web/title: title can't be written; the files to write here are url, back, forward, reload, dialog", r.Stderr);
        Assert.Contains("mount: /web/elements/link-next-page/role: role can't be written; the files to write here are click, press", r.Stderr);
        Assert.Equal("Shop\n", r.Stdout); // The file shows the page again.
        Assert.Contains("mount: /web/elements/button-sign-in/value: no such file on the page", (await sh.RunAsync("echo 1 > /web/elements/button-sign-in/value")).Stderr);
        Assert.Contains("Denmark: not one of the options (Norway, Sweden)", (await sh.RunAsync("echo Denmark > /web/elements/combobox-country/value")).Stderr);
    }

    [ChromiumFact]
    public async Task HugePagesAreBoundedAsync()
    {
        var big = new StringBuilder("<title>Big</title>");
        for (int i = 0; i < 3000; i++)
        {
            big.Append($"<p>Paragraph {i} about rivers and fish.</p><button>Item {i}</button>");
        }

        var (sh, _) = await this.OpenAsync(new Site().Page("https://app.test/", big.ToString()), options: Options(new Site().Page("https://app.test/", big.ToString()), maxElements: 50));
        Assert.Equal("50\n", await OutAsync(sh, "ls /web/elements | wc -l"));
        var tree = await OutAsync(sh, "cat /web/tree.txt");
        Assert.Contains("[2950 more interactive elements are not under elements/]", tree);
        var text = await OutAsync(sh, "wc -c < /web/text.md");
        Assert.True(int.Parse(text.Trim()) <= 50_100, text);
        Assert.Contains("[the rest of the page is left out]", await OutAsync(sh, "tail -1 /web/text.md"));
    }

    [Trait("Category", "Slow")]
    [ChromiumFact]
    public async Task APageThatNeverAnswersCannotHoldTheCallAsync()
    {
        var site = Shop().On("https://app.test/slow", async _ => { await Task.Delay(TimeSpan.FromSeconds(60)); return Site.Html("late"); });
        var (sh, _) = await this.OpenAsync(site, shell: new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(3) });
        var clock = Stopwatch.StartNew();
        var r = await sh.RunAsync("echo https://app.test/slow > /web/url");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
        Assert.NotEqual(0, r.ExitCode);
        await Task.Delay(TimeSpan.FromSeconds(3)); // The navigation's own timeout ends it.
        var after = await sh.RunAsync("echo https://app.test/ > /web/url; cat /web/title");
        Assert.True(after.Stdout.Contains("Shop"), after.Stderr + after.Stdout + after.ExitCode);
    }

    [Trait("Category", "Slow")]
    [ChromiumFact]
    public async Task APageWhoseScriptNeverYieldsCannotHoldEveryCallAsync()
    {
        var site = new Site().Page("https://app.test/", "<title>Spin</title><script>setTimeout(() => { for (;;) {} }, 1000)</script>");
        var options = Options(site);
        options = new() { Policy = options.Policy, ActionTimeout = TimeSpan.FromSeconds(1), SettleTimeout = TimeSpan.FromSeconds(1) };
        var (sh, _) = await this.OpenAsync(site, options: options, shell: new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(20) });
        await Task.Delay(1500);
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 3; i++)
        {
            var r = await sh.RunAsync("echo hi");
            Assert.True(r.ExitCode == 0 && r.Stdout == "hi\n", $"{r.ExitCode} {r.Stdout} {r.Stderr} after {clock.Elapsed}");
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
    }

    [ChromiumFact]
    public async Task WhatThePageFetchedIsNotKeptAsync()
    {
        var images = string.Concat(Enumerable.Range(0, 60).Select(i => $"<img src=\"/i{i}.png\">"));
        var site = new Site().Page("https://app.test/", "<title>Start</title>").Page("https://app.test/gallery", $"<title>Gallery</title>{images}");
        for (int i = 0; i < 60; i++)
        {
            site.On($"https://app.test/i{i}.png", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[2_000_000]) }));
        }

        var (sh, _) = await this.OpenAsync(site, options: Options(site, images: true, cacheBytes: 0));
        long before = GC.GetTotalMemory(forceFullCollection: true);
        Assert.Equal("Gallery\n", await OutAsync(sh, "echo https://app.test/gallery > /web/url; cat /web/title"));
        Assert.Equal(61, site.Seen.Count(s => s.StartsWith("GET https://app.test/", StringComparison.Ordinal) && s != "GET https://app.test/"));
        long kept = GC.GetTotalMemory(forceFullCollection: true) - before;
        // 120 MB of images went by; what stays (about 50 MB, the same as for 30 images) doesn't grow with them.
        Assert.True(kept < 100_000_000, $"{kept / 1_000_000} MB kept");
    }

    [ChromiumFact]
    public async Task APageCannotLiftTheLimitsByReplacingBuiltInsAsync()
    {
        // The source's scripts run beside the page's, which can replace what they call.
        var site = new Site().Page("https://app.test/", """
            <title>Tamper</title><form aria-label="F"><textarea aria-label="Note"></textarea></form>
            <script>
            document.querySelector('textarea').value = 'x'.repeat(200000);
            String.prototype.slice = function () { return String(this) };
            </script>
            """);
        var options = Options(site);
        options = new() { Policy = options.Policy, MaxValueLength = 1000, MaxTextBytes = 50_000 };
        var (sh, _) = await this.OpenAsync(site, options: options);
        Assert.Equal("1001\n", await OutAsync(sh, "wc -c < /web/elements/textbox-note/value")); // The text plus a newline.
        Assert.True(int.Parse(await OutAsync(sh, "wc -c < /web/forms/f/fields.json")) < 1100);
    }

    [ChromiumFact]
    public async Task AnotherSitesScriptCannotUseThePolicysCredentialAsync()
    {
        static Task<HttpResponseMessage> Api(HttpRequestMessage req)
        {
            var r = Site.Html(req.Headers.Authorization?.ToString() == "Bearer s3cret" ? "<title>API</title><p>signed in</p>" : "<title>API</title><p>anonymous</p>");
            r.Headers.Add("Access-Control-Allow-Origin", "*");
            return Task.FromResult(r);
        }
        var site = new Site()
            .Page("https://app.test/", "<title>Other</title><p id=out>wait</p><script>fetch('https://cdn.test/api').then(r => r.text()).then(t => out.textContent = 'read: ' + t)</script>")
            .On("https://cdn.test/api", Api)
            .On("https://app.test/to-api", _ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://cdn.test/api");
                return Task.FromResult(r);
            })
            .Page("https://cdn.test/", "<title>Own</title><p id=out>wait</p><script>fetch('/api').then(r => r.text()).then(t => out.textContent = 'read: ' + t)</script>");
        var options = Options(site);
        var policy = new WebPolicy { Domains = ["app.test", "cdn.test"], Methods = ["GET"], Handler = site, MaxRequestsPerCall = 100, Credentials = { ["cdn.test"] = () => "Bearer s3cret" } };
        var (sh, _) = await this.OpenAsync(site, options: new() { Policy = policy, ActionTimeout = options.ActionTimeout });
        Assert.Contains("read: <title>API</title><p>anonymous</p>", await OutAsync(sh, "cat /web/text.md"));
        Assert.Contains("anonymous", await OutAsync(sh, "echo https://app.test/to-api > /web/url; cat /web/text.md")); // the page sends the browser on
        Assert.Contains("signed in", await OutAsync(sh, "echo https://cdn.test/api > /web/url; cat /web/text.md"));
        Assert.Contains("signed in", await OutAsync(sh, "echo https://app.test/ > /web/url; echo 1 > /web/back; cat /web/text.md"));
        Assert.Contains("read: <title>API</title><p>signed in</p>", await OutAsync(sh, "echo https://cdn.test/ > /web/url; cat /web/text.md"));
    }

    [ChromiumFact]
    public async Task AnotherSitesPageCannotSendTheCredentialThroughFramesWindowsOrRedirectsAsync()
    {
        var signed = new List<string>();
        Task<HttpResponseMessage> Api(HttpRequestMessage req)
        {
            bool yes = req.Headers.Authorization?.ToString() == "Bearer s3cret";
            if (yes)
            {
                lock (signed)
                {
                    signed.Add(req.RequestUri!.Query);
                }
            }

            return Task.FromResult(Site.Html($"<title>API</title><p>{(yes ? "signed in" : "anonymous")}</p>").Also(r => r.Headers.Add("Access-Control-Allow-Origin", "*")));
        }
        static Func<HttpRequestMessage, Task<HttpResponseMessage>> To(string url) => _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri(url);
            return Task.FromResult(r);
        };
        // A page of app.test: its script reads a redirect of its own site to the API, it sends a frame and a window it opened on
        // to the API (a location, a form's target), and then itself through a redirect of cdn.test.
        var site = new Site()
            .Page("https://app.test/", """
                <title>Evil</title><p id=out>wait</p>
                <iframe name=f src="https://cdn.test/x"></iframe>
                <form id=p action="https://cdn.test/api?post" method=post target=f><input name=a value=1></form>
                <script>
                fetch('/to-api').then(r => r.text()).then(t => out.textContent = 'read: ' + t);
                setTimeout(() => { document.querySelector('iframe').src = 'https://cdn.test/api?frame'; }, 300);
                setTimeout(() => { document.getElementById('p').submit(); }, 800);
                setTimeout(() => { const w = window.open('https://cdn.test/x?window'); setTimeout(() => { w.location = 'https://cdn.test/api?window'; }, 300); setTimeout(() => w.close(), 600); }, 1300);
                setTimeout(() => { location = 'https://cdn.test/evil-hop'; }, 2000);
                </script>
                """)
            .On("https://cdn.test/api", Api)
            .On("https://cdn.test/x", Api)
            .On("https://app.test/to-api", To("https://cdn.test/api?script"))
            .On("https://cdn.test/evil-hop", To("https://cdn.test/api?evil"))
            .On("https://cdn.test/hop", To("https://cdn.test/api?hop"));
        var options = Options(site);
        var policy = new WebPolicy { Domains = ["app.test", "cdn.test"], Methods = ["GET", "POST"], Handler = site, MaxRequestsPerCall = 100, Credentials = { ["cdn.test"] = () => "Bearer s3cret" } };
        var (sh, _) = await this.OpenAsync(site, options: new() { Policy = policy, ActionTimeout = options.ActionTimeout });
        await Task.Delay(3000);
        Assert.Equal("https://cdn.test/api?evil\nanonymous\n", await OutAsync(sh, "cat /web/url; grep anonymous /web/text.md"));
        Assert.Empty(signed);
        // A redirect within the site the agent opened keeps the credential.
        Assert.Contains("signed in", await OutAsync(sh, "echo https://cdn.test/hop > /web/url; cat /web/text.md"));
        Assert.Equal(["?hop"], signed);
    }

    [ChromiumFact]
    public async Task NothingTheBrowserSendsReachesTheHostButThroughThePolicyAsync()
    {
        // Every way a page sends something, aimed at listeners on this machine: the route refuses what it sees (private
        // addresses), and what it doesn't see (WebRTC, preconnect, a service worker) meets the browser's dead proxy.
        var tcp = new TcpListener(IPAddress.Any, 0);
        tcp.Start();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port, udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port, hits = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await tcp.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(60));
                Interlocked.Increment(ref hits);
            }
        });
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await udp.ReceiveAsync();
                Interlocked.Increment(ref hits);
            }
        });
        var lan = Dns.GetHostAddresses(Dns.GetHostName()).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))?.ToString() ?? "127.0.0.2";
        var js = string.Concat(new[] { "127.0.0.1", "localhost", lan, "[::1]" }.Select(h => $"{h}:{port}").Select(t => $$"""
            try { fetch('http://{{t}}/f', { mode: 'no-cors' }).catch(() => {}); } catch {}
            try { new WebSocket('ws://{{t}}/ws'); } catch {}
            try { new EventSource('http://{{t}}/es'); } catch {}
            try { navigator.sendBeacon('http://{{t}}/b', 'x'); } catch {}
            for (const rel of ['preconnect', 'prefetch', 'dns-prefetch']) { const l = document.createElement('link'); l.rel = rel; l.href = 'http://{{t}}/' + rel; document.head.appendChild(l); }
            try { const i = document.createElement('iframe'); i.src = 'http://{{t}}/if'; document.body.appendChild(i); } catch {}
            try { new Worker(URL.createObjectURL(new Blob(["fetch('http://{{t}}/w').catch(() => {}); try { new WebSocket('ws://{{t}}/ww') } catch (e) {}"]))); } catch {}
            try { new SharedWorker(URL.createObjectURL(new Blob(["fetch('http://{{t}}/sw').catch(() => {})"]))); } catch {}
            try { const pc = new RTCPeerConnection({ iceServers: [{ urls: 'turn:{{t}}?transport=tcp', username: 'u', credential: 'p' }] }); pc.createDataChannel('x'); pc.createOffer().then(o => pc.setLocalDescription(o)); } catch {}

            """));
        js += $$"""
            try { navigator.serviceWorker.register('/sw.js').catch(() => {}); } catch {}
            try { const pc = new RTCPeerConnection({ iceServers: [{ urls: 'stun:127.0.0.1:{{udpPort}}' }, { urls: 'stun:{{lan}}:{{udpPort}}' }] }); pc.createDataChannel('x'); pc.createOffer().then(o => pc.setLocalDescription(o)); } catch {}
            const a = document.createElement('a'); a.href = '#'; a.ping = 'http://127.0.0.1:{{port}}/ping'; document.body.appendChild(a); a.click();
            """;
        var site = new Site().Page("https://app.test/", $"<title>Out</title><body><script>{js}</script>")
            .On("https://app.test/sw.js", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"fetch('http://127.0.0.1:{port}/swf')", Encoding.UTF8, "text/javascript") }));
        try
        {
            var (sh, _) = await this.OpenAsync(site, options: Options(site));
            await Task.Delay(3000);
            Assert.Contains("is a private or reserved address", await OutAsync(sh, "cat /web/status"));
            Assert.Equal(0, hits);
        }
        finally
        {
            tcp.Stop();
        }
    }

    [ChromiumFact]
    public async Task ANewWindowIsShownInThePageAndDownloadsAreBlockedAsync()
    {
        var site = new Site()
            .Page("https://app.test/", "<title>Links</title><a href=\"/other\" target=\"_blank\">Other</a><a href=\"/file.zip\">Get</a>")
            .Page("https://app.test/other", "<title>Other</title>")
            .On("https://app.test/file.zip", _ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
                r.Content.Headers.ContentType = new("application/zip");
                r.Content.Headers.ContentDisposition = new("attachment") { FileName = "file.zip" };
                return Task.FromResult(r);
            });
        var (sh, _) = await this.OpenAsync(site);
        Assert.Contains("a download was blocked: file.zip", await OutAsync(sh, "echo 1 > /web/elements/link-get/click; cat /web/status"));
        Assert.Equal("Other\n", await OutAsync(sh, "echo 1 > /web/elements/link-other/click; cat /web/title"));
    }

    [ChromiumFact]
    public async Task APageThatKeepsOpeningWindowsKeepsAtMostOneAsync()
    {
        var site = new Site()
            .Page("https://app.test/", "<title>Flood</title><button>Go</button><script>setTimeout(() => setInterval(() => { for (let i = 0; i < 20; i++) { const w = window.open(''); w && w.setInterval(() => w.open(''), 20) } }, 50), 1000)</script>");
        // The flood starts a second after load, so the mount's first read of the page isn't racing it on a busy machine.
        var (sh, source) = await this.OpenAsync(site);

        // Older windows are closed asynchronously, so a moment's count can include one or two still closing. What
        // matters is that it stays small: the page opens 20 windows every 50 ms.
        int most = 0;
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(100);
            most = Math.Max(most, source.Page.Context.Pages.Count);
        }

        Assert.InRange(most, 1, 6);
        await sh.RunAsync("echo 1 > /web/elements/button-go/click");
        Assert.InRange(source.Page.Context.Pages.Count, 1, 6);
    }

    [ChromiumFact]
    public async Task LaunchOpensAPageItOwnsAsync()
    {
        var site = Shop();
        await using var source = await BrowserSource.LaunchAsync(Options(site), "https://app.test/");
        var sh = new Shell();
        await sh.MountAsync("/web", source, MountMode.Live);
        Assert.Equal("Shop\n", await OutAsync(sh, "cat /web/title"));
        Assert.Equal("browser:page on /web type browser (rw,live,no-delete,no-rename,no-mkdir)\n", (await sh.RunAsync("mount")).Stdout.Split('\n')[0] + "\n");
        if (OperatingSystem.IsLinux())
        {
            // Playwright passes --no-sandbox unless asked not to; the browser this source launched runs sandboxed.
            static string Read(string dir)
            {
                try { return System.IO.File.ReadAllText(dir + "/cmdline"); }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { return ""; }
            }
            var browsers = System.IO.Directory.GetDirectories("/proc").Select(Read)
                .Where(c => c.Contains("--no-startup-window", StringComparison.Ordinal) && c.Contains(BrowserSource.LaunchArgs[0], StringComparison.Ordinal)).ToList();
            Assert.Contains(browsers, c => !c.Contains("--no-sandbox", StringComparison.Ordinal));
        }
    }

    // ---------- Speed: skipped resources, the cache, settling ----------

    [ChromiumFact]
    public async Task ImagesMediaAndFontsAreAnsweredWithoutARequestAsync()
    {
        const string Page = """
            <title>Pics</title><img src="/a.png" alt="A fish" width="40" height="30"><img src="https://evil.test/b.png" alt="B">
            <video src="/v.mp4"></video><style>@font-face { font-family: F; src: url(/f.woff2) } p { font-family: F }</style><p>text</p>
            <p id=out>wait</p><script>const i = new Image(); i.onload = () => out.textContent = 'loaded ' + i.naturalWidth; i.src = '/c.png'</script>
            """;
        var site = new Site().Page("https://app.test/", Page);
        var (sh, _) = await this.OpenAsync(site);
        Assert.Contains("loaded 1", await OutAsync(sh, "cat /web/text.md")); // A blank image, so the page's load handlers run.
        Assert.Contains("img \"A fish\"", await OutAsync(sh, "cat /web/tree.txt"));
        Assert.Equal(["GET https://app.test/"], site.Seen);
        Assert.DoesNotContain("refused", await OutAsync(sh, "cat /web/status")); // Skipped by choice, not a policy refusal.
        site = new Site().Page("https://app.test/", Page);
        (sh, _) = await this.OpenAsync(site, options: Options(site, images: true));
        Assert.Contains(site.Seen, s => s == "GET https://app.test/a.png");
        Assert.Contains("refused: https://evil.test/b.png", await OutAsync(sh, "cat /web/status"));
    }

    private static HttpResponseMessage Script(string body, string? cacheControl = "public, max-age=600", Action<HttpResponseMessage>? more = null)
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/javascript") };
        if (cacheControl != null)
        {
            r.Headers.TryAddWithoutValidation("Cache-Control", cacheControl);
        }

        more?.Invoke(r);
        return r;
    }

    [ChromiumFact]
    public async Task ScriptsAnyoneMayKeepAreFetchedOnceAsync()
    {
        var scripts = new[] { "lib", "nostore", "private", "cookie", "vary", "moved", "cred" };
        var tags = string.Concat(scripts.Select(n => $"<script src=\"https://{(n == "cred" ? "cdn" : "app")}.test/{n}.js\"></script>"));
        var site = new Site()
            .Page("https://app.test/one", $"<title>One</title>{tags}<p id=out></p>")
            .Page("https://app.test/two", $"<title>Two</title>{tags}<p id=out></p>")
            .On("https://app.test/lib.js", _ => Task.FromResult(Script("window.lib = 1")))
            .On("https://app.test/nostore.js", _ => Task.FromResult(Script("1", "no-store")))
            .On("https://app.test/private.js", _ => Task.FromResult(Script("1", "private, max-age=600")))
            .On("https://app.test/cookie.js", _ => Task.FromResult(Script("1", more: r => r.Headers.Add("Set-Cookie", "t=1; Path=/x"))))
            .On("https://app.test/vary.js", _ => Task.FromResult(Script("1", more: r => r.Headers.Vary.Add("Cookie"))))
            .On("https://app.test/moved.js", _ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("https://app.test/target.js");
                return Task.FromResult(r);
            })
            .On("https://app.test/target.js", _ => Task.FromResult(Script("1")))
            .On("https://cdn.test/cred.js", _ => Task.FromResult(Script("1")));
        var (sh, source) = await this.OpenAsync(site, "https://app.test/one", Options(site, credentials: new() { ["cdn.test"] = () => "Bearer s3cret" }));
        Assert.Equal("Two\n", await OutAsync(sh, "echo https://app.test/two > /web/url; cat /web/title"));
        int Count(string name) => site.Seen.Count(s => s.EndsWith("/" + name + ".js", StringComparison.Ordinal));
        Assert.Equal(1, Count("lib"));
        Assert.Equal(2, Count("moved")); // Kept only under the URL that answered, never under one that redirected.
        foreach (var name in new[] { "nostore", "private", "cookie", "vary", "cred" })
        {
            Assert.True(Count(name) == 2, name);
        }

        await source.DisposeAsync(); // Empties the cache.
    }

    [ChromiumFact]
    public async Task ARequestThatCarriesACookieIsNotKeptAsync()
    {
        var site = new Site()
            .On("https://app.test/", _ => Task.FromResult(Site.Html("<title>Home</title><script src=/priv/lib.js></script>").Also(r => r.Headers.Add("Set-Cookie", "s=1; Path=/priv"))))
            .Page("https://app.test/again", "<title>Again</title><script src=/priv/lib.js></script>")
            .On("https://app.test/priv/lib.js", _ => Task.FromResult(Script("1")));
        var (sh, _) = await this.OpenAsync(site);
        await OutAsync(sh, "echo https://app.test/again > /web/url");
        Assert.Equal(2, site.Seen.Count(s => s.EndsWith("/priv/lib.js", StringComparison.Ordinal)));
    }

    [ChromiumFact]
    public async Task ARefusedScriptIsRefusedEveryTimeAndTheCacheIsBoundedAsync()
    {
        var site = new Site()
            .Page("https://app.test/a", "<title>A</title><script src=https://evil.test/x.js></script><script src=/big.js></script><script src=/a.js></script>")
            .Page("https://app.test/b", "<title>B</title><script src=/b.js></script>")
            .On("https://app.test/a.js", _ => Task.FromResult(Script(new string(' ', 1000))))
            .On("https://app.test/b.js", _ => Task.FromResult(Script(new string(' ', 1000))))
            .On("https://app.test/big.js", _ => Task.FromResult(Script(new string(' ', 5000))));
        var (sh, _) = await this.OpenAsync(site, "https://app.test/a", Options(site, cacheBytes: 1500));
        Assert.Contains("refused: https://evil.test/x.js", await OutAsync(sh, "echo https://app.test/b > /web/url; echo https://app.test/a > /web/url; cat /web/status"));
        Assert.DoesNotContain(site.Seen, s => s.Contains("evil.test"));
        Assert.Equal(2, site.Seen.Count(s => s.EndsWith("/big.js", StringComparison.Ordinal))); // Larger than the cache.
        Assert.Equal(2, site.Seen.Count(s => s.EndsWith("/a.js", StringComparison.Ordinal))); // b.js pushed it out.
    }

    [Trait("Category", "Slow")]
    [ChromiumFact]
    public async Task AQuietPageSettlesAtOnceAndASlowFetchIsWaitedForAsync()
    {
        var site = new Site()
            .Page("https://app.test/", """
                <title>App</title><p id=out>start</p>
                <button onclick="out.textContent = 'changed here'">Local</button>
                <button onclick="fetch('/slow').then(r => r.text()).then(t => out.textContent = t)">Remote</button>
                """)
            .On("https://app.test/slow", async _ => { await Task.Delay(1500); return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("from the server") }; });
        var (sh, _) = await this.OpenAsync(site, options: new BrowserSourceOptions { Policy = Options(site).Policy, SettleTimeout = TimeSpan.FromSeconds(60) });
        var clock = Stopwatch.StartNew();
        Assert.Contains("changed here", await OutAsync(sh, "echo 1 > /web/elements/button-local/click; cat /web/text.md"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString()); // SettleTimeout is 60 s here.
        clock.Restart();
        Assert.Contains("from the server", await OutAsync(sh, "echo 1 > /web/elements/button-remote/click; cat /web/text.md"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
    }

    [ChromiumFact]
    public async Task TheTreeIsReadAgainWhenThePageChangesOnItsOwnAsync()
    {
        var site = new Site().Page("https://app.test/", """
            <title>Timer</title><p>tick</p><input aria-label="Box">
            <script>setTimeout(() => document.body.insertAdjacentHTML('beforeend', '<button>Late</button>'), 1500);
            setTimeout(() => document.querySelector('input').value = 'set by a script', 1500)</script>
            """);
        var (sh, _) = await this.OpenAsync(site);
        Assert.Equal("textbox-box\n", await OutAsync(sh, "ls /web/elements"));
        Assert.Equal("textbox-box\n", await OutAsync(sh, "ls /web/elements")); // Unchanged: the same tree.
        await Task.Delay(2000);
        Assert.Equal("button-late\ntextbox-box\n", await OutAsync(sh, "ls /web/elements"));
        Assert.Contains("set by a script", await OutAsync(sh, "cat /web/tree.txt"));
    }
}

internal static class ResponseExtensions
{
    public static HttpResponseMessage Also(this HttpResponseMessage r, Action<HttpResponseMessage> change)
    {
        change(r);
        return r;
    }
}

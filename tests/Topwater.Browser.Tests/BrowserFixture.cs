// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Topwater.Browser.Tests;

/// <summary>
/// Marks a test that needs Chromium. It installs Chromium the first time, into the user's Playwright cache. Where that fails,
/// the test is skipped with the reason, except in CI, where it runs and fails.
/// </summary>
public class ChromiumFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> s_missing = new(() =>
    {
        try { return Microsoft.Playwright.Program.Main(["install", "chromium"]) == 0 ? null : "the Chromium install failed"; }
        catch (Exception e) { return $"Chromium can't be installed: {e.Message}"; }
    });

    public ChromiumFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("CI") is not { Length: > 0 } && s_missing.Value is { } why)
        {
            this.Skip = $"{why} (run `pwsh bin/Release/net10.0/playwright.ps1 install chromium`)";
        }
    }
}

/// <summary>
/// Shares one Chromium, launched with the source's flags, among all the tests. Each test opens its own context.
/// </summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    private IPlaywright? _playwright;
    public IBrowser Browser { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Microsoft.Playwright.Program.Main(["install", "chromium"]);
        this._playwright = await Playwright.CreateAsync();
        this.Browser = await this._playwright.Chromium.LaunchAsync(new() { Args = [.. BrowserSource.LaunchArgs] });
    }

    public async Task DisposeAsync()
    {
        if (this.Browser != null)
        {
            await this.Browser.CloseAsync();
        }

        this._playwright?.Dispose();
    }
}

// Not parallel: one test reads the process-wide heap size, and the whole project shares this one collection.
[CollectionDefinition("browser", DisableParallelization = true)]
public sealed class BrowserCollection : ICollectionFixture<BrowserFixture>;

/// <summary>
/// Serves sites from memory through the web policy's handler, so nothing reaches the network. <c>Seen</c> lists every request.
/// </summary>
public sealed class Site : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpRequestMessage, Task<HttpResponseMessage>>> _routes = new(StringComparer.Ordinal);
    private Func<HttpRequestMessage, Task<HttpResponseMessage>?>? _fallback;
    public List<string> Seen { get; } = [];

    /// <summary>
    /// Sets a handler that answers what no route does, whenever it returns a task.
    /// </summary>
    public Site Fallback(Func<HttpRequestMessage, Task<HttpResponseMessage>?> answer)
    {
        this._fallback = answer;
        return this;
    }

    /// <summary>
    /// Serves <paramref name="html"/> at a URL, ignoring the query.
    /// </summary>
    public Site Page(string url, string html) => this.On(url, _ => Task.FromResult(Html(html)));

    public Site On(string url, Func<HttpRequestMessage, Task<HttpResponseMessage>> answer)
    {
        this._routes[url] = answer;
        return this;
    }

    public static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (this.Seen)
        {
            this.Seen.Add($"{request.Method} {request.RequestUri}");
        }

        var key = request.RequestUri!.GetLeftPart(UriPartial.Path);
        return this._routes.TryGetValue(key, out var answer) ? await answer(request)
            : this._fallback?.Invoke(request) is { } other ? await other
            : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<title>Not found</title>", Encoding.UTF8, "text/html") };
    }
}

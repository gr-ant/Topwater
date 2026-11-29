// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Polly;
using Polly.Simmy;
using Polly.Simmy.Fault;
using Polly.Simmy.Outcomes;

namespace Topwater.Tests;

// docs/web.md, "Fault testing with Polly": the block between the markers is the page's example, word for word.
// begin docs/web.md

/// <summary>
/// Runs every request through a Polly pipeline before the handler that really sends it.
/// </summary>
internal sealed class ChaosHandler : DelegatingHandler
{
    private readonly ResiliencePipeline<HttpResponseMessage> _pipeline;

    public ChaosHandler(ResiliencePipeline<HttpResponseMessage> pipeline, HttpMessageHandler inner)
        : base(inner)
    {
        this._pipeline = pipeline;
    }

    /// <summary>
    /// A policy for api.example.com whose 2nd request gets a 503 and whose 3rd loses its connection.
    /// </summary>
    public static WebPolicy Policy(HttpMessageHandler inner)
    {
        var requests = 0;
        var chaos = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddChaosOutcome(new ChaosOutcomeStrategyOptions<HttpResponseMessage>
            {
                EnabledGenerator = _ => ValueTask.FromResult(Interlocked.Increment(ref requests) == 2),
                OutcomeGenerator = _ => ValueTask.FromResult<Outcome<HttpResponseMessage>?>(
                    Outcome.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
                InjectionRate = 1,
            })
            .AddChaosFault(new ChaosFaultStrategyOptions
            {
                EnabledGenerator = _ => ValueTask.FromResult(Volatile.Read(ref requests) == 3),
                FaultGenerator = _ => ValueTask.FromResult<Exception?>(new HttpRequestException("connection reset (injected)")),
                InjectionRate = 1,
            })
            .Build();
        return new WebPolicy { Domains = ["api.example.com"], Handler = new ChaosHandler(chaos, inner) };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return await this._pipeline.ExecuteAsync(async ct => await base.SendAsync(request, ct).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
    }
}

// end docs/web.md

/// <summary>
/// The Polly chaos example in docs/web.md runs as the page says, and the page shows the code that runs here.
/// </summary>
public class PollyChaosDocTests
{
    private const string Loop = "for i in 1 2 3 4; do curl -s -o /dev/null -w '%{http_code}\\n' https://api.example.com/health; echo \"exit $?\"; done";

    [Fact]
    public async Task ChaosPipelineAsWebPolicyHandlerAsync()
    {
        using var inner = new OkHandler();
        var shell = new Shell().AllowWeb(ChaosHandler.Policy(inner));

        var r = await shell.RunAsync(Loop);

        Assert.Equal("200\nexit 0\n503\nexit 0\n000\nexit 56\n200\nexit 0\n", r.Stdout);
        Assert.Equal(2, inner.Sent); // the 503 and the dropped connection never reached the real handler
    }

    [Fact]
    public void RealHandlerSettingsPassThePolicyCheck()
    {
        // The handler chain may not follow redirects or keep cookies; WebSession checks every handler in it.
        using var real = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        new Shell().AllowWeb(ChaosHandler.Policy(real));

        using var redirecting = new SocketsHttpHandler { UseCookies = false };
        Assert.Throws<ArgumentException>(() => new Shell().AllowWeb(ChaosHandler.Policy(redirecting)));
    }

    [Fact]
    public async Task LatencyPastThePolicyTimeoutIsACurlTimeoutAsync()
    {
        // The page's claim about AddChaosLatency: a slow response past WebPolicy.Timeout ends the request with exit 28.
        using var inner = new OkHandler();
        var slow = new ResiliencePipelineBuilder<HttpResponseMessage>().AddChaosLatency(1, TimeSpan.FromSeconds(30)).Build();
        var shell = new Shell().AllowWeb(new WebPolicy
        {
            Domains = ["api.example.com"], Timeout = TimeSpan.FromMilliseconds(200), Handler = new ChaosHandler(slow, inner),
        });

        var r = await shell.RunAsync("curl -s https://api.example.com/health; echo \"exit $?\"");

        Assert.Equal("exit 28\n", r.Stdout);
        Assert.Equal(0, inner.Sent);
    }

    [Fact]
    public void DocsShowTheTestedCode()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "docs", "web.md")))
        {
            root = Path.GetDirectoryName(root) ?? throw new FileNotFoundException("docs/web.md");
        }

        var doc = File.ReadAllText(Path.Combine(root, "docs", "web.md")).Replace("\r\n", "\n");
        var test = File.ReadAllText(Path.Combine(root, "tests", "Topwater.Tests", "PollyChaosDocTests.cs")).Replace("\r\n", "\n");
        var start = doc.IndexOf("```csharp\n// Polly.Core", StringComparison.Ordinal);
        Assert.True(start >= 0, "docs/web.md has no Polly example");
        var block = doc[(doc.IndexOf('\n', start) + 1)..doc.IndexOf("```\n", start + 10, StringComparison.Ordinal)];
        var region = test[(test.IndexOf("// begin docs/web.md\n", StringComparison.Ordinal) + 21)..test.IndexOf("// end docs/web.md", StringComparison.Ordinal)];
        Assert.Equal(Lines(region), Lines(block).Where(l => !l.StartsWith("// Polly.Core", StringComparison.Ordinal) && !l.StartsWith("using ", StringComparison.Ordinal)));
    }

    private static string[] Lines(string text)
    {
        return text.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray();
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok\n") });
        }
    }
}

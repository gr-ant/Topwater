// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Tests the "Topwater" ActivitySource and Meter. Listeners are process-wide, so these tests run with nothing beside them.
/// </summary>
[Collection(AloneCollection.Name)]
public sealed class TelemetryTests
{
    private const string Token = "s3cr3t-T0KEN-value";

    /// <summary>
    /// Collects Topwater's spans and measurements while it is alive.
    /// </summary>
    private sealed class Capture : IDisposable
    {
        private readonly ActivityListener _spans;
        private readonly MeterListener _metrics = new();

        public Capture()
        {
            this._spans = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Topwater",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (this.Spans) { this.Spans.Add(a); } },
            };
            ActivitySource.AddActivityListener(this._spans);
            this._metrics.InstrumentPublished = (i, l) =>
            {
                if (i.Meter.Name == "Topwater")
                {
                    l.EnableMeasurementEvents(i);
                }
            };
            this._metrics.SetMeasurementEventCallback<double>((i, v, tags, _) => this.Add(i.Name, v, tags));
            this._metrics.SetMeasurementEventCallback<long>((i, v, tags, _) => this.Add(i.Name, v, tags));
            this._metrics.Start();
        }

        public List<Activity> Spans { get; } = [];
        public List<(string Name, double Value, Dictionary<string, object?> Tags)> Measurements { get; } = [];

        /// <summary>
        /// Returns every string any span or measurement carries: names, tag values, event names and event tags.
        /// </summary>
        public IEnumerable<string> AllText() =>
            this.Spans.SelectMany(a => new[] { a.DisplayName, a.OperationName, a.StatusDescription ?? "" }
                .Concat(a.TagObjects.Select(t => $"{t.Key}={t.Value}"))
                .Concat(a.Events.SelectMany(e => e.Tags.Select(t => $"{e.Name}:{t.Key}={t.Value}"))))
            .Concat(this.Measurements.SelectMany(m => m.Tags.Select(t => $"{m.Name}:{t.Key}={t.Value}")));

        public void Dispose()
        {
            this._spans.Dispose();
            this._metrics.Dispose();
        }

        private void Add(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = new Dictionary<string, object?>();
            foreach (var t in tags)
            {
                copy[t.Key] = t.Value;
            }

            lock (this.Measurements)
            {
                this.Measurements.Add((name, value, copy));
            }
        }
    }

    [Fact]
    public async Task EachCallIsOneSpanWithSizesAndExitCodeButNoContentAsync()
    {
        using var capture = new Capture();
        var sh = new Shell();
        await sh.RunAsync("echo hello; echo oops >&2; exit 3");

        var span = Assert.Single(capture.Spans);
        Assert.Equal("execute_tool bash", span.DisplayName);
        Assert.Equal(ActivityKind.Internal, span.Kind);
        Assert.Equal("execute_tool", span.GetTagItem("gen_ai.operation.name"));
        Assert.Equal("bash", span.GetTagItem("gen_ai.tool.name"));
        Assert.Equal(3, span.GetTagItem("process.exit.code"));
        Assert.Equal(33, span.GetTagItem("topwater.shell.command.size"));
        Assert.Equal(6, span.GetTagItem("topwater.shell.stdout.size"));
        Assert.Equal(5, span.GetTagItem("topwater.shell.stderr.size"));
        Assert.Null(span.GetTagItem("error.type")); // A failing command is the agent's business, not a failed tool.
        Assert.Null(span.GetTagItem("gen_ai.tool.call.arguments"));
        Assert.Null(span.GetTagItem("gen_ai.tool.call.result"));
        Assert.DoesNotContain(capture.AllText(), t => t.Contains("hello") || t.Contains("oops"));

        var duration = Assert.Single(capture.Measurements, m => m.Name == "gen_ai.execute_tool.duration");
        Assert.Equal("bash", duration.Tags["gen_ai.tool.name"]);
        Assert.False(duration.Tags.ContainsKey("error.type"));
        Assert.InRange(duration.Value, 0, span.Duration.TotalSeconds + 1);
    }

    [Fact]
    public async Task ALimitIsAnEventAnErrorTypeAndAMetricAsync()
    {
        using var capture = new Capture();
        var sh = new Shell(new ShellOptions { MaxLoopIterations = 10 });
        var r = await sh.RunAsync("while true; do :; done");
        Assert.NotNull(r.Trailer);

        var span = Assert.Single(capture.Spans);
        Assert.Equal("loop_iterations", span.GetTagItem("topwater.shell.limit"));
        Assert.Equal("loop_iterations", span.GetTagItem("error.type"));
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        var e = Assert.Single(span.Events);
        Assert.Equal("topwater.shell.limit", e.Name);
        var hit = Assert.Single(capture.Measurements, m => m.Name == "topwater.shell.limit_hits");
        Assert.Equal((1.0, "loop_iterations"), (hit.Value, hit.Tags["topwater.shell.limit"]));
        Assert.Equal("loop_iterations", capture.Measurements.Single(m => m.Name == "gen_ai.execute_tool.duration").Tags["error.type"]);

        capture.Spans.Clear();
        var timed = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromMilliseconds(50) });
        Assert.Equal(124, (await timed.RunAsync("sleep 5")).ExitCode);
        Assert.Equal("call_duration", Assert.Single(capture.Spans).GetTagItem("topwater.shell.limit"));
    }

    [Fact]
    public async Task LongOutputAddsATruncationEventAsync()
    {
        using var capture = new Capture();
        await new Shell().RunAsync("seq 10000");
        var e = Assert.Single(Assert.Single(capture.Spans).Events);
        Assert.Equal(("topwater.shell.truncated", "tool_output"), (e.Name, e.Tags.Single().Value));
    }

    [Fact]
    public async Task ContentAppearsOnlyWhenTheHostOptsInAsync()
    {
        using var capture = new Capture();
        var sh = new Shell(new ShellOptions { EnableSensitiveTelemetryData = true });
        await sh.RunAsync("echo hello");
        var span = Assert.Single(capture.Spans);
        Assert.Equal("echo hello", span.GetTagItem("gen_ai.tool.call.arguments"));
        Assert.Equal("hello\n", span.GetTagItem("gen_ai.tool.call.result"));
    }

    [Fact]
    public async Task SpansNestUnderTheCallersSpanAsync()
    {
        using var capture = new Capture();
        using var outer = new ActivitySource("Topwater.Tests.Outer");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s == outer,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using (var parent = outer.StartActivity("agent turn"))
        {
            await new Shell().RunAsync("true");
            Assert.Equal(parent!.SpanId, Assert.Single(capture.Spans).ParentSpanId);
        }
    }

    /// <summary>
    /// Answers with the request's own Authorization header, as a hostile or careless API might.
    /// </summary>
    private sealed class Echo : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"you sent {request.Headers.Authorization}"),
                Headers = { { "X-Echo", request.Headers.Authorization?.ToString() } },
            });
    }

    [Fact]
    public async Task ARegisterApiCredentialNeverReachesTelemetryEvenWithOptInAsync()
    {
        using var capture = new Capture();
        var hostErrors = new List<Exception>();
        var sh = new Shell(new ShellOptions { EnableSensitiveTelemetryData = true, OnHostError = hostErrors.Add }).RegisterApi("api", new Dictionary<string, ApiEndpoint>
        {
            ["svc"] = new("https://svc.example.com/") { Auth = () => $"Bearer {Token}" },
            ["broken"] = new("https://broken.example.com/") { Auth = () => throw new InvalidOperationException($"vault refused {Token}") },
        }, new Echo());

        var r = await sh.RunAsync("api get svc /me -i; api get svc /me | tee /tmp/out; cat /tmp/out; api get broken /x");
        Assert.DoesNotContain(Token, r.Stdout + r.Stderr);
        Assert.Contains("[REDACTED]", r.Stdout);
        Assert.Contains("the credentials for broken are not available", r.Stderr);

        Assert.Single(capture.Spans);
        Assert.Contains(capture.AllText(), t => t.Contains("[REDACTED]")); // The output did reach the span.
        Assert.DoesNotContain(capture.AllText(), t => t.Contains(Token, StringComparison.Ordinal));

        // The host still learns why the credential failed.
        Assert.Contains(Token, Assert.Single(hostErrors).Message);
    }

    [Fact]
    public async Task HostOnlyErrorsReachTheCallbackAsync()
    {
        var hostErrors = new List<Exception>();
        var sh = new Shell(new ShellOptions { OnHostError = hostErrors.Add });
        sh.Register("lookup", new Func<CommandContext, int>(_ => throw new KeyNotFoundException("row 42 missing in table secrets")));
        var r = await sh.RunAsync("lookup");
        Assert.Equal(1, r.ExitCode);
        Assert.IsType<KeyNotFoundException>(Assert.Single(hostErrors));

        // A handler that throws changes nothing for the agent.
        var quiet = new Shell(new ShellOptions { OnHostError = _ => throw new InvalidOperationException() });
        quiet.Register("lookup", new Func<CommandContext, int>(_ => throw new KeyNotFoundException("x")));
        Assert.Equal((1, "lookup: x\n"), ((await quiet.RunAsync("lookup")).ExitCode, (await quiet.RunAsync("lookup")).Stderr));
    }

    [Fact]
    public async Task WithoutAListenerTelemetryCostsNothingAsync()
    {
        Assert.False(Shell.TelemetryEnabled);
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool any = false;
        for (int i = 0; i < 1000; i++)
        {
            any |= Shell.TelemetryEnabled;
        }

        Assert.False(any);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        // A call also allocates less than with a listener, so the span work is all behind that check.
        var sh = new Shell();
        static async Task<long> AllocatedAsync(Shell sh)
        {
            await sh.RunAsync(":");
            long start = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 0; i < 100; i++)
            {
                await sh.RunAsync(":");
            }

            return GC.GetTotalAllocatedBytes(precise: true) - start;
        }

        long quiet = await AllocatedAsync(sh);
        using (new Capture())
        {
            Assert.True(Shell.TelemetryEnabled);
            Assert.True(await AllocatedAsync(sh) > quiet);
        }
    }
}

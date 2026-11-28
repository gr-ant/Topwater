// Copyright (c) Grant Miller. Licensed under the MIT License.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// The telemetry every project of the sample shares, in the place Aspire's templates put it.
/// </summary>
public static class Extensions
{
    // Topwater's shell, then Agent Framework's agent spans and Microsoft.Extensions.AI's chat and tool spans (their defaults).
    private static readonly string[] s_sources = ["Topwater", "Experimental.Microsoft.Agents.AI", "Experimental.Microsoft.Extensions.AI"];

    /// <summary>
    /// Sends logs, the sources' spans and their metrics to Aspire's dashboard, or, run outside Aspire, to the console.
    /// </summary>
    /// <typeparam name="TBuilder">The host builder's type.</typeparam>
    /// <param name="builder">The host builder.</param>
    /// <returns>The same builder.</returns>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        var telemetry = builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing.AddSource(builder.Environment.ApplicationName).AddSource(s_sources))
            .WithMetrics(metrics => metrics.AddMeter(s_sources));

        // Aspire sets the endpoint when it starts the project.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            telemetry.UseOtlpExporter();
        }
        else
        {
            telemetry.WithTracing(tracing => tracing.AddConsoleExporter()).WithMetrics(metrics => metrics.AddConsoleExporter());
        }

        return builder;
    }
}

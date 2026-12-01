// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace Topwater.Mcp.Server;

/// <summary>
/// Provides extension methods that add a Topwater MCP server to an ASP.NET Core app.
/// </summary>
/// <remarks>
/// <code>
/// builder.Services.AddTopwaterMcpServer(o => o.Authentication = TopwaterAuthentication.ApiKey);
/// app.MapTopwaterMcp();
/// </code>
/// </remarks>
[Experimental("TW004")]
public static class TopwaterServerExtensions
{
    /// <summary>
    /// Adds the server: the MCP SDK in stateless mode with one tool, <c>bash</c>, and the registry of machines.
    /// </summary>
    /// <param name="services">The app's services.</param>
    /// <param name="configure">Sets the server's options, or <see langword="null"/> for the defaults (loopback only, no store).</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="ArgumentException">An API key hash is not a SHA-256 hash in hexadecimal, or API key mode has no keys.</exception>
    public static IServiceCollection AddTopwaterMcpServer(this IServiceCollection services, Action<TopwaterServerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new TopwaterServerOptions();
        configure?.Invoke(options);
        Validate(options);

        services.AddSingleton(options);
        services.AddSingleton<MachineRegistry>();
        services.AddHostedService(sp => sp.GetRequiredService<MachineRegistry>());
#pragma warning disable TW019 // the operator's way to change a running machine (docs/mcp-server.md)
        services.AddSingleton(sp => new TopwaterMachines(sp.GetRequiredService<MachineRegistry>()));
#pragma warning restore TW019
        services.AddHostedService<StartupCheck>();
        // Kestrel's default is no limit on connections.
        services.PostConfigure<KestrelServerOptions>(k => k.Limits.MaxConcurrentConnections ??= 1000);
        if (options.Authentication == TopwaterAuthentication.Host)
        {
            services.AddAuthorization();
        }

        var description = MachineTool.ServerDescription(options);
        services.AddMcpServer(o =>
        {
            o.ServerInfo = new Implementation { Name = "topwater", Version = Version, Description = description };
            o.ServerInstructions = description;
        })
        .WithHttpTransport(t => t.SessionMode = HttpServerSessionMode.Stateless)
        .WithTools([new MachineTool(options)]);
        return services;
    }

    /// <summary>
    /// Maps the MCP endpoint, with the server's checks in front of it.
    /// </summary>
    /// <remarks>
    /// With <see cref="TopwaterAuthentication.Host"/> the endpoint also requires authorization.
    /// </remarks>
    /// <param name="endpoints">The app's endpoints.</param>
    /// <param name="pattern">The route, <c>/mcp</c> by default.</param>
    /// <returns>A builder for further conventions, such as an authorization policy.</returns>
    public static IEndpointConventionBuilder MapTopwaterMcp(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern = "/mcp")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = endpoints.ServiceProvider.GetRequiredService<TopwaterServerOptions>();
        var guard = new RequestGuard(options);
        var builder = endpoints.MapMcp(pattern);
        builder.Add(endpoint =>
        {
            // Fail closed: an endpoint the guard cannot wrap must not be served.
            var next = endpoint.RequestDelegate ?? throw new InvalidOperationException($"the MCP endpoint {endpoint.DisplayName} cannot be guarded");
            endpoint.RequestDelegate = context => guard.InvokeAsync(context, next);
        });
        if (options.Authentication == TopwaterAuthentication.Host)
        {
            builder.RequireAuthorization();
        }

        return builder;
    }

    private static string Version { get; } =
        typeof(TopwaterServerExtensions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    private static void Validate(TopwaterServerOptions options)
    {
        if (options.Authentication == TopwaterAuthentication.ApiKey && options.ApiKeys.Count == 0)
        {
            throw new ArgumentException("API key authentication needs at least one key in ApiKeys");
        }

        foreach (var (name, hash) in options.ApiKeys)
        {
            if (string.IsNullOrWhiteSpace(name) || hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            {
                throw new ArgumentException($"API key '{name}': the value must be the key's SHA-256 hash, 64 hexadecimal digits");
            }
        }

        if (options.MaxMachines < 1 || options.MaxQueuedCallsPerMachine < 1 || options.CallReserveBytes < 1 || options.MaxRequestBodyBytes < 1
            || options.MaxRequestsPerSecond < 1 || options.MaxRequestsPerMinute < 1)
        {
            throw new ArgumentException("the server's caps must be positive");
        }
    }

    /// <summary>
    /// Refuses to run without authentication on anything but loopback, reading the addresses Kestrel actually bound.
    /// </summary>
    private sealed class StartupCheck(TopwaterServerOptions options, IServer server, ILogger<StartupCheck> logger) : IHostedLifecycleService
    {
        public Task StartedAsync(CancellationToken cancellationToken)
        {
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
            if (options.Authentication == TopwaterAuthentication.None && addresses.FirstOrDefault(a => !IsLoopback(a)) is { } open)
            {
                throw new InvalidOperationException(
                    $"Topwater MCP server: no authentication, but listening on {open}, which is not a loopback address. " +
                    "Listen on localhost only, or set Authentication to ApiKey or Host.");
            }

            if (options.Authentication == TopwaterAuthentication.ApiKey)
            {
                logger.LogWarning("Topwater MCP server: everyone who uses one API key shares one machine; give each person or service its own key.");
            }

            return Task.CompletedTask;
        }

        private static bool IsLoopback(string address)
        {
            // "http://+:80", "http://*:80" and "http://0.0.0.0:80" are not URIs with a loopback host.
            if (!Uri.TryCreate(address.Replace("://+", "://any-host", StringComparison.Ordinal).Replace("://*", "://any-host", StringComparison.Ordinal), UriKind.Absolute, out var uri))
            {
                return false;
            }

            return uri.IsLoopback && (uri.HostNameType != UriHostNameType.Dns || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

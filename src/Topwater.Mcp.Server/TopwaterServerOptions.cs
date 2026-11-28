// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Mcp.Server;

/// <summary>
/// Specifies who may call the server and who a call's machine belongs to.
/// </summary>
[Experimental("TW004")]
public enum TopwaterAuthentication
{
    /// <summary>
    /// No authentication: the server answers only on loopback addresses, and every call is the principal <c>local</c>.
    /// </summary>
    None,

    /// <summary>
    /// A key in a request header (<see cref="TopwaterServerOptions.ApiKeyHeader"/>), checked against
    /// <see cref="TopwaterServerOptions.ApiKeys"/>; the principal is <c>key:</c> and the key's name.
    /// </summary>
    ApiKey,

    /// <summary>
    /// The host app's own ASP.NET Core authentication, such as Entra ID; the principal is <c>entra:</c>, the tenant id and the
    /// object id of the signed-in user.
    /// </summary>
    Host,
}

/// <summary>
/// Represents the settings of a Topwater MCP server: who may connect, the caps on machines and memory, and how each machine
/// is set up and saved.
/// </summary>
/// <remarks>
/// See docs/mcp-server.md for what each setting protects against.
/// </remarks>
[Experimental("TW004")]
public sealed class TopwaterServerOptions
{
    /// <summary>
    /// Gets or sets who may call the server. The default is <see cref="TopwaterAuthentication.None"/>, which serves loopback
    /// only.
    /// </summary>
    public TopwaterAuthentication Authentication { get; set; }

    /// <summary>
    /// Gets the API keys, by name: each value is the key's SHA-256 hash in hexadecimal, never the key itself.
    /// </summary>
    /// <remarks>
    /// Callers who share a key share one machine. Give each person or service its own key.
    /// </remarks>
    public IDictionary<string, string> ApiKeys { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets the request header that carries the API key. The default is <c>X-Api-Key</c>.
    /// </summary>
    public string ApiKeyHeader { get; set; } = "X-Api-Key";

    /// <summary>
    /// Gets the values of the <c>Origin</c> header that are allowed, such as <c>https://example.com</c>. A request that has
    /// an <c>Origin</c> header not in this list is refused with 403. The default is empty: browsers' pages are refused.
    /// </summary>
    public IList<string> AllowedOrigins { get; } = new List<string>();

    /// <summary>
    /// Gets or sets the most machines the server holds at once. Past it an idle machine is evicted to make room. The
    /// default is 64.
    /// </summary>
    public int MaxMachines { get; set; } = 64;

    /// <summary>
    /// Gets or sets the most calls one machine may have waiting or running. The default is 4.
    /// </summary>
    public int MaxQueuedCallsPerMachine { get; set; } = 4;

    /// <summary>
    /// Gets or sets how long a machine may sit unused before it is saved (when there is a <see cref="Store"/>) and dropped.
    /// The default is 30 minutes.
    /// </summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets or sets the memory the machines may use together, in bytes, or <see langword="null"/> (the default) for 70% of
    /// the memory available to the process, which honours a container's memory limit.
    /// </summary>
    public long? MemoryBudgetBytes { get; set; }

    /// <summary>
    /// Gets or sets the memory set aside for each running call beyond what the machine keeps afterwards, in bytes. It sets
    /// how many calls run at once. The default, 224 MB, is the worst rise measured at the server's per-machine limits
    /// (148 MB, extracting archives on a nearly full disk) plus 50%: with 25% a call still ran out of memory once.
    /// </summary>
    public long CallReserveBytes { get; set; } = 224L << 20;

    /// <summary>
    /// Gets or sets how long a call waits for its turn when the memory budget allows no more calls at once. The default is
    /// 10 seconds.
    /// </summary>
    public TimeSpan CallSlotWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the shortest time between two saves of one machine. A crash loses at most this much work. The default
    /// is 30 seconds.
    /// </summary>
    public TimeSpan SaveInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets where machines are saved, or <see langword="null"/> (the default) to keep them in memory only, so that
    /// an evicted machine comes back empty.
    /// </summary>
    public IShellStore? Store { get; set; }

    /// <summary>
    /// Gets or sets the function that makes a principal's <see cref="ShellOptions"/>, or <see langword="null"/> (the
    /// default) for the server's limits: 32 MB of files, 8 MB strings, 60-second calls and 32 MB extractions.
    /// </summary>
    /// <remarks>
    /// The options it returns are used as they are, so set the limits too. They must not set
    /// <see cref="ShellOptions.FileSystem"/>, which machines would share; put starting files in
    /// <see cref="ConfigureMachine"/>. When they set no <see cref="ShellOptions.OnHostError"/>, the server logs host errors.
    /// </remarks>
    public Func<string, ShellOptions>? CreateOptions { get; set; }

    /// <summary>
    /// Gets or sets the function that sets up each machine (commands, mounts, web access) when it is created and every time
    /// it is loaded from the store, before its saved files are restored.
    /// </summary>
    /// <remarks>
    /// When this is set, the tool and server descriptions say the machine may reach real systems, since the server cannot
    /// tell what a machine was given.
    /// </remarks>
    public Func<TopwaterMachine, CancellationToken, Task>? ConfigureMachine { get; set; }

    /// <summary>
    /// Gets or sets how long <see cref="ConfigureMachine"/>, and each <see cref="TopwaterMachine.OnEnd"/> handler, may run.
    /// The default is 30 seconds.
    /// </summary>
    public TimeSpan ConfigureTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the <c>bash</c> tool's description, or <see langword="null"/> (the default) for the standard text.
    /// </summary>
    public string? ToolDescription { get; set; }

    /// <summary>
    /// Gets or sets the largest request body, in bytes. The default is 1 MB.
    /// </summary>
    public long MaxRequestBodyBytes { get; set; } = 1L << 20;

    /// <summary>
    /// Gets or sets how many requests one principal may make per second. The default is 10.
    /// </summary>
    public int MaxRequestsPerSecond { get; set; } = 10;

    /// <summary>
    /// Gets or sets how many requests one principal may make per minute. The default is 600.
    /// </summary>
    public int MaxRequestsPerMinute { get; set; } = 600;
}

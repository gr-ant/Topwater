// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Mcp.Server;

/// <summary>
/// Represents one principal's machine while <see cref="TopwaterServerOptions.ConfigureMachine"/> sets it up.
/// </summary>
[Experimental("TW004")]
public sealed class TopwaterMachine
{
    private readonly List<Func<CancellationToken, Task>> _onEnd = [];

    internal TopwaterMachine(Shell shell, ClaimsPrincipal user, string principal, bool restored)
    {
        this.Shell = shell;
        this.User = user;
        this.Principal = principal;
        this.Restored = restored;
    }

    /// <summary>
    /// Gets the machine's shell. Register commands, mounts and web access on it.
    /// </summary>
    public Shell Shell { get; }

    /// <summary>
    /// Gets the user of the call that created the machine, as ASP.NET Core authenticated it.
    /// </summary>
    public ClaimsPrincipal User { get; }

    /// <summary>
    /// Gets who the machine belongs to: <c>local</c>, <c>key:</c> and an API key's name, or <c>entra:</c>, a tenant id, a
    /// colon and an object id.
    /// </summary>
    public string Principal { get; }

    /// <summary>
    /// Gets a value indicating whether the machine's saved files and variables are restored from the store right after the
    /// setup ends.
    /// </summary>
    /// <remarks>
    /// Changes staged in a mount when the machine was saved come back as pending changes of that mount.
    /// </remarks>
    public bool Restored { get; }

    /// <summary>
    /// Adds a handler that runs when the machine is dropped (idle, evicted for room, or at shutdown), after its last save.
    /// Use it to apply or discard a mount's pending changes and to release what the setup acquired.
    /// </summary>
    /// <param name="handler">The handler; its token fires after <see cref="TopwaterServerOptions.ConfigureTimeout"/>.</param>
    public void OnEnd(Func<CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (this._onEnd)
        {
            this._onEnd.Add(handler);
        }
    }

    internal Func<CancellationToken, Task>[] EndHandlers()
    {
        lock (this._onEnd)
        {
            return [.. this._onEnd];
        }
    }
}

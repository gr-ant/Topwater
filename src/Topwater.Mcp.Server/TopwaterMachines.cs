// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Mcp.Server;

/// <summary>
/// Changes a caller's machine while it runs: mount a folder, copy files in, register a program. For your own admin
/// endpoint or background job, never for the model.
/// </summary>
/// <remarks>
/// <para>
/// The server registers this as a singleton; get it from the app's services. The MCP endpoint never calls it: what reaches a
/// machine through here is decided by your code, behind your own authentication, so a caller's model can't ask for a host
/// folder. See docs/mcp-server.md.
/// </para>
/// <para>
/// A change lasts as long as the loaded machine. Files written into it are saved with it; a mount source or a program is
/// not, so after the machine is dropped and loaded again, only what <see cref="TopwaterServerOptions.ConfigureMachine"/> sets
/// up is there. Add what must always be there in <see cref="TopwaterServerOptions.ConfigureMachine"/>.
/// </para>
/// </remarks>
[Experimental("TW019")]
public sealed class TopwaterMachines
{
    private readonly MachineRegistry _registry;

    internal TopwaterMachines(MachineRegistry registry) => this._registry = registry;

    /// <summary>
    /// Runs <paramref name="change"/> on the principal's machine if it is loaded, between its calls.
    /// </summary>
    /// <remarks>
    /// The change waits for the call that is running and runs before the next, under the machine's call lock. With
    /// <see cref="ShellOptions.Audit"/> on it is written to the audit trail as tool <c>host_mount</c> with
    /// <paramref name="action"/> as its command line. The model's next output starts with <paramref name="note"/>, so it
    /// learns about the change. The machine is saved as after a call.
    /// </remarks>
    /// <param name="principal">
    /// Whose machine: <c>local</c>, <c>key:</c> and an API key's name, or <c>entra:</c>, a tenant id, a colon and an object id.
    /// </param>
    /// <param name="action">What the change does, for the audit trail, such as <c>mount /srv/docs /mnt/docs read-only</c>.</param>
    /// <param name="note">
    /// A line for the model, such as <c>[the operator mounted the team's docs at /mnt/docs, read-only]</c>, or
    /// <see langword="null"/> for none.
    /// </param>
    /// <param name="change">The work, given the machine (use <see cref="TopwaterMachine.Shell"/>) and the token.</param>
    /// <param name="cancellationToken">A token that cancels the wait for the running call and is passed to the work.</param>
    /// <returns>
    /// <see langword="true"/> when the change ran; <see langword="false"/> when the principal has no loaded machine (it has
    /// made no call yet, or its machine was dropped while idle).
    /// </returns>
    /// <exception cref="System.IO.IOException">
    /// The audit log is unavailable and <see cref="AuditOptions.StopOnSinkFailure"/> is set, so the change was not made.
    /// </exception>
    public Task<bool> ChangeAsync(string principal, string action, string? note, Func<TopwaterMachine, CancellationToken, Task> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(change);
        return this._registry.ChangeAsync(principal, action, note, change, cancellationToken);
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Threading;

namespace Topwater.Agents;

/// <summary>
/// Provides one lock per <see cref="Shell"/>, shared by every executor and file store made over it, because a shell is
/// not thread-safe and an agent can call several tools at once.
/// </summary>
internal static class ShellGate
{
    private static readonly ConditionalWeakTable<Shell, SemaphoreSlim> s_gates = new();

    /// <summary>
    /// Gets the lock for <paramref name="shell"/>.
    /// </summary>
    /// <param name="shell">The shell the lock guards.</param>
    /// <returns>The same lock for every caller with the same shell.</returns>
    public static SemaphoreSlim For(Shell shell) => s_gates.GetValue(shell, static _ => new SemaphoreSlim(1, 1));
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Stores saved machines between evictions and restarts.
/// </summary>
/// <remarks>
/// <para>
/// A key is 64 lowercase hexadecimal digits, a SHA-256 hash of the principal, so no user name or tenant id becomes a
/// name in the store. What is read back is checked against the machine's limits, as any snapshot is.
/// </para>
/// <para>
/// Write access to a store is a write path to real systems: a saved machine's staged mount changes come back as that
/// mount's pending changes, which the host may later apply under the user's credentials. Only the server may write it.
/// </para>
/// </remarks>
[Experimental("TW004")]
public interface IShellStore
{
    /// <summary>
    /// Opens a saved machine for reading.
    /// </summary>
    /// <param name="key">The machine's key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The saved machine's stream, or <see langword="null"/> when nothing is stored under <paramref name="key"/>.</returns>
    ValueTask<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a machine, replacing what is stored under its key only once the write has finished.
    /// </summary>
    /// <param name="key">The machine's key.</param>
    /// <param name="write">Writes the machine to the stream it is given.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the machine is stored.</returns>
    ValueTask WriteAsync(string key, Func<Stream, CancellationToken, ValueTask> write, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes what is stored under a key, if anything.
    /// </summary>
    /// <param name="key">The machine's key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the machine is deleted.</returns>
    ValueTask DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>
/// Reads saved machines back from an <see cref="IShellStore"/> under a machine's limits.
/// </summary>
[Experimental("TW004")]
internal static class ShellStoreReader
{
    /// <summary>
    /// Reads a saved machine through a buffer of at most the size the limits allow, then loads it on the thread pool with
    /// the machine's limits, never the file's.
    /// </summary>
    internal static async Task<ShellSnapshot?> ReadAsync(IShellStore store, string key, ShellOptions options, CancellationToken cancellationToken)
    {
        var stream = await store.OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        var buffer = new MemoryStream();
        await using (stream.ConfigureAwait(false))
        {
            long max = ShellSnapshot.MaxArchiveBytes(options);
            var chunk = new byte[81920];
            int n;
            while ((n = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + n > max)
                {
                    throw new InvalidDataException($"the saved machine is larger than this machine's limits allow ({max} bytes)");
                }

                buffer.Write(chunk, 0, n);
            }
        }

        buffer.Position = 0;
        return await Task.Run(() => ShellSnapshot.Load(buffer, options), cancellationToken).ConfigureAwait(false);
    }
}

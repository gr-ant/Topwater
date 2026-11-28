// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Mcp.Server;

/// <summary>
/// Stores saved machines as files in one directory: <c>&lt;key&gt;.topwater</c>.
/// </summary>
/// <remarks>
/// <para>
/// The directory is created readable and writable by the owner only, and on Unix the store refuses a directory that its
/// group or others may write, since writing a saved machine queues changes for that user's mounted sources (see
/// <see cref="IShellStore"/>). Files are written to a temporary file and then moved into place, so a crash never leaves
/// half a machine. A file that fails to load is renamed <c>&lt;key&gt;.topwater.bad</c>.
/// </para>
/// <para>
/// Files older than <see cref="Retention"/> are deleted, and the oldest go first when the directory holds more than
/// <see cref="MaxBytes"/>. <see cref="KeyFor"/> gives the file name of one principal's machine.
/// </para>
/// </remarks>
[Experimental("TW004")]
public sealed class FileShellStore : IShellStore
{
    private const string Extension = ".topwater";
    private const string BadExtension = ".topwater.bad";
    private static readonly Regex s_key = new("^[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// Initializes a new instance of the <see cref="FileShellStore"/> class, creating the directory if it does not exist.
    /// </summary>
    /// <param name="directory">The directory that holds the saved machines.</param>
    /// <exception cref="InvalidOperationException">The directory cannot be written, or on Unix its group or others may write it.</exception>
    public FileShellStore(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        this.Directory = Path.GetFullPath(directory);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                System.IO.Directory.CreateDirectory(this.Directory);
            }
            else
            {
                System.IO.Directory.CreateDirectory(this.Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if ((File.GetUnixFileMode(this.Directory) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                {
                    throw new InvalidOperationException($"the store directory {this.Directory} may be written by its group or others; make it the server's own (chmod 700)");
                }
            }

            // Fail at start, not at the first save, which happens long after the call that needed it.
            var probe = Path.Combine(this.Directory, $".probe-{Guid.NewGuid():N}.tmp");
            using (OpenNew(probe))
            {
            }

            File.Delete(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"the store directory {this.Directory} cannot be written: {e.Message}", e);
        }
    }

    /// <summary>
    /// Gets the directory that holds the saved machines.
    /// </summary>
    public string Directory { get; }

    /// <summary>
    /// Gets how long a saved machine is kept after its last save. The default is 24 hours.
    /// </summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets the most bytes the saved machines may take together. The default is 10 GB.
    /// </summary>
    public long MaxBytes { get; init; } = 10L << 30;

    /// <summary>
    /// Gets the store key of a principal's machine: the SHA-256 hash, in lowercase hexadecimal, of the length-prefixed
    /// fields <c>topwater.machine</c> and the principal. Its file is the key followed by <c>.topwater</c>.
    /// </summary>
    /// <param name="principal">The principal, such as <c>local</c>, <c>key:alice</c> or <c>entra:TENANT:OBJECT</c>.</param>
    /// <returns>The key.</returns>
    public static string KeyFor(string principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        using var data = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var field in new[] { "topwater.machine", principal })
        {
            var bytes = Encoding.UTF8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            data.Write(length);
            data.Write(bytes);
        }
        return Convert.ToHexString(SHA256.HashData(data.ToArray())).ToLowerInvariant();
    }

    /// <inheritdoc/>
    public ValueTask<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = this.PathFor(key);
        try
        {
            return new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true));
        }
        catch (FileNotFoundException)
        {
            return new((Stream?)null);
        }
    }

    /// <inheritdoc/>
    public async ValueTask WriteAsync(string key, Func<Stream, CancellationToken, ValueTask> write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var path = this.PathFor(key);
        var temp = Path.Combine(this.Directory, $"{key}.{Guid.NewGuid():N}.tmp");
        try
        {
            var file = OpenNew(temp);
            await using (file.ConfigureAwait(false))
            {
                await write(file, cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <inheritdoc/>
    public ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
    {
        File.Delete(this.PathFor(key));
        return default;
    }

    /// <summary>
    /// Renames a file that failed to load, so the operator can look at it and the next save starts afresh.
    /// </summary>
    internal void MoveAside(string key)
    {
        try
        {
            File.Move(this.PathFor(key), Path.Combine(this.Directory, key + BadExtension), overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Deletes files past <see cref="Retention"/>, temporary files left by a crash, and the oldest files past
    /// <see cref="MaxBytes"/>.
    /// </summary>
    internal void Prune(DateTime now)
    {
        var files = new DirectoryInfo(this.Directory).EnumerateFiles().ToList();
        foreach (var f in files)
        {
            bool saved = f.Name.EndsWith(Extension, StringComparison.Ordinal) || f.Name.EndsWith(BadExtension, StringComparison.Ordinal);
            var age = now - f.LastWriteTimeUtc;
            if (saved ? age > this.Retention : f.Name.EndsWith(".tmp", StringComparison.Ordinal) && age > TimeSpan.FromHours(1))
            {
                TryDelete(f.FullName);
                f.Refresh();
            }
        }

        var kept = files.Where(f => f.Exists && (f.Name.EndsWith(Extension, StringComparison.Ordinal) || f.Name.EndsWith(BadExtension, StringComparison.Ordinal)))
            .OrderBy(f => f.LastWriteTimeUtc).ToList();
        long total = kept.Sum(f => f.Length);
        foreach (var f in kept)
        {
            if (total <= this.MaxBytes)
            {
                break;
            }

            total -= f.Length;
            TryDelete(f.FullName);
        }
    }

    private string PathFor(string key)
    {
        // The key is used in a path, so nothing but the hash shape is accepted.
        if (key is null || !s_key.IsMatch(key))
        {
            throw new ArgumentException("a store key is 64 lowercase hexadecimal digits", nameof(key));
        }

        return Path.Combine(this.Directory, key + Extension);
    }

    private static FileStream OpenNew(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            // Saved machines hold what users typed and read: the owner only.
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new(path, options);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

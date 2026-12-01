// Copyright (c) Grant Miller. Licensed under the MIT License.

// The compiled interpreter kept between processes (PythonOptions.CacheDirectory). It is machine code the host will run,
// so a file is used only when (Unix) it and its folder belong to this user and nobody else may write them, and it
// carries an HMAC under a secret key that lives in that folder, readable by this user only. See docs/python.md.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Wasmtime;

namespace Topwater.Python;

internal static class CompileCache
{
    private const string KeyFile = "cache.key";
    private const int KeySize = 32;
    private const int MaxCached = 256 << 20; // the compiled interpreter is about 42 MB
    private const int OthersWrite = 0b000_010_010; // S_IWGRP | S_IWOTH
    private const int TypeMask = 0xF000, TypeDirectory = 0x4000, TypeRegular = 0x8000;
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// The first fields of the .NET runtime's own stat result (System.Native's FileStatus, unchanged since .NET Core 1.0);
    /// the size leaves room for the fields after them.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Size = 512)]
    private struct FileStatus
    {
        public int Flags;
        public int Mode;
        public uint Uid;
        public uint Gid;
    }

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_FStat")]
    private static extern int FStat(SafeFileHandle fd, out FileStatus status);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LStat")]
    private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out FileStatus status);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetEUid")]
    private static extern uint GetEUid();

    /// <summary>
    /// Whether a stat result is of this type, owned by the effective user, and writable by nobody else.
    /// </summary>
    private static bool Mine(FileStatus st, int type) => (st.Mode & TypeMask) == type && st.Uid == GetEUid() && (st.Mode & OthersWrite) == 0;

    /// <summary>
    /// Unix: the folder (not a link to one) belongs to this user and only this user may change what is in it, so nobody else
    /// can plant or swap a file there. Windows: not checked (docs/python.md says to use a folder only your user can reach).
    /// </summary>
    private static bool FolderIsMine(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            return LStat(dir, out var st) == 0 && Mine(st, TypeDirectory);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false; // can't check: never trust the cache
        }
    }

    /// <summary>
    /// Reads a file of the (checked) folder through one handle: Unix requires a regular file, not a link, owned by this user
    /// and writable by nobody else, as the handle itself says. Null when it is missing, larger than <paramref name="max"/>, or
    /// fails a check.
    /// </summary>
    private static byte[]? ReadMine(string path, int max)
    {
        try
        {
            if (!OperatingSystem.IsWindows() && (LStat(path, out var link) != 0 || (link.Mode & TypeMask) != TypeRegular))
            {
                return null;
            }

            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!OperatingSystem.IsWindows() && (FStat(f.SafeFileHandle, out var st) != 0 || !Mine(st, TypeRegular)))
            {
                return null;
            }

            if (f.Length > max)
            {
                return null;
            }

            var data = new byte[f.Length];
            f.ReadExactly(data);
            return data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// The HMAC key for cache files in <paramref name="dir"/>: the folder's secret (made on first use: 32 random bytes in
    /// <c>cache.key</c>, 0600) bound to the pinned module and the Wasmtime version. Null when the folder can't be made or
    /// trusted; the interpreter is then compiled and not cached.
    /// </summary>
    internal static byte[]? Key(string dir, string version)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(dir);
            }
            else
            {
                Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            if (!FolderIsMine(dir))
            {
                return null;
            }

            var path = Path.Combine(dir, KeyFile);
            if (!File.Exists(path))
            {
                try
                {
                    WriteNew(path, RandomNumberGenerator.GetBytes(KeySize));
                }
                catch (IOException)
                {
                    // another process made it first: read theirs
                }
            }

            var secret = ReadMine(path, KeySize);
            if (secret is not { Length: KeySize })
            {
                // short, long, or not ours to trust (a link, open to others): replaced as a whole, in our own folder, which
                // makes every cache file there stale; compiled again once rather than never cached again
                var tmp = Path.Combine(dir, $".key-{Path.GetRandomFileName()}.tmp");
                WriteNew(tmp, RandomNumberGenerator.GetBytes(KeySize));
                File.Move(tmp, path, overwrite: true);
                secret = ReadMine(path, KeySize);
            }

            return secret is { Length: KeySize } ? [.. secret, .. Encoding.UTF8.GetBytes($" {Wasi.ModuleSha256} {version}")] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The compiled module at <paramref name="path"/>, or null when it is missing, foreign, or its HMAC under
    /// <paramref name="key"/> doesn't match.
    /// </summary>
    internal static Module? Load(Engine engine, string path, byte[] key)
    {
        if (!FolderIsMine(Path.GetDirectoryName(path)!) || ReadMine(path, MaxCached) is not { Length: > 32 } blob)
        {
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(blob.AsSpan(0, 32), HMACSHA256.HashData(key, blob.AsSpan(32))))
        {
            return null;
        }

        try
        {
            return Module.Deserialize(engine, "python", blob[32..]);
        }
        catch (WasmtimeException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the compiled module for later processes, through an unpredictable temporary name. A cache that can't be
    /// written is skipped.
    /// </summary>
    internal static void Store(string path, byte[] key, byte[] body)
    {
        string? tmp = Path.Combine(Path.GetDirectoryName(path)!, $".python-{Path.GetRandomFileName()}.tmp");
        try
        {
            WriteNew(tmp, [.. HMACSHA256.HashData(key, body), .. body]);
            File.Move(tmp, path, overwrite: true);
            tmp = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (tmp is not null)
            {
                try
                {
                    File.Delete(tmp);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static void WriteNew(string path, byte[] data)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnly;
        }

        using var f = new FileStream(path, options);
        f.Write(data);
    }
}

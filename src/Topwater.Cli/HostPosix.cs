// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Topwater.Cli;

/// <summary>
/// Wraps the POSIX calls the control channel needs and .NET doesn't offer: a path's owner (lstat), the effective user id,
/// and the user id of the process on the other end of a Unix socket.
/// </summary>
internal static class HostPosix
{
    private static readonly Architecture s_arch = RuntimeInformation.ProcessArchitecture;
    private static readonly bool s_linux = OperatingSystem.IsLinux() && s_arch is Architecture.X64 or Architecture.Arm64;

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStat(string path, byte[] buf);

    // On x64 macOS plain lstat is the old struct with 32-bit inode numbers; the 64-bit one (arm64's only) is lstat$INODE64.
    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int LStatInode64(string path, byte[] buf);

    [DllImport("libc", EntryPoint = "__lxstat", SetLastError = true)]
    private static extern int LXStat(int version, string path, byte[] buf);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static extern int GetPeerEid(nint fd, out uint uid, out uint gid);

    /// <summary>
    /// Gets this process's effective user id.
    /// </summary>
    public static uint EffectiveUserId => GetEffectiveUserId();

    /// <summary>
    /// Gets the owner of a path without following a last link, or <see langword="null"/> where this platform's struct stat
    /// isn't known (Linux other than x64 and arm64) or the path is missing.
    /// </summary>
    public static uint? Owner(string path)
    {
        if (!s_linux && !OperatingSystem.IsMacOS())
        {
            return null;
        }

        var (symbol, offset) = StatLayout(OperatingSystem.IsMacOS(), s_arch);
        var buf = new byte[512];
        int r;
        try
        {
            r = symbol == "lstat$INODE64" ? LStatInode64(path, buf) : LStat(path, buf);
        }
        catch (EntryPointNotFoundException)
        {
            r = LXStat(s_arch == Architecture.Arm64 ? 0 : 1, path, buf);   // glibc before 2.33.
        }

        return r != 0 ? null : BitConverter.ToUInt32(buf, offset);
    }

    /// <summary>
    /// Gets the lstat symbol to call and where st_uid is in the struct it fills: the 64-bit-inode struct on macOS (offset
    /// 16; on x64 that is <c>lstat$INODE64</c>, since plain lstat fills the old struct, where 16 is st_gid), the generic
    /// Linux layout on arm64 (24) and the x64 one (28).
    /// </summary>
    internal static (string Symbol, int UidOffset) StatLayout(bool mac, Architecture arch) =>
        mac ? (arch == Architecture.X64 ? "lstat$INODE64" : "lstat", 16) : ("lstat", arch == Architecture.Arm64 ? 24 : 28);

    /// <summary>
    /// Gets the user id of the process on the other end of a connected Unix socket (Linux <c>SO_PEERCRED</c>, macOS
    /// <c>getpeereid</c>), or <see langword="null"/> when it can't be read; the caller then refuses.
    /// </summary>
    public static uint? PeerUid(Socket socket)
    {
        if (OperatingSystem.IsMacOS())
        {
            return GetPeerEid(socket.Handle, out var uid, out _) == 0 ? uid : null;
        }

        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        // SO_PEERCRED is 17 on most Linux architectures and 21 on PowerPC.
        int option = s_arch switch
        {
            Architecture.X64 or Architecture.X86 or Architecture.Arm or Architecture.Arm64 or Architecture.RiscV64
                or Architecture.LoongArch64 or Architecture.S390x or Architecture.Armv6 => 17,
            Architecture.Ppc64le => 21,
            _ => -1,
        };
        if (option < 0)
        {
            return null;
        }

        var credentials = new byte[12];   // struct ucred: pid, uid, gid
        try
        {
            return socket.GetRawSocketOption(1, option, credentials) == 12 ? BitConverter.ToUInt32(credentials, 4) : null;   // SOL_SOCKET
        }
        catch (SocketException)
        {
            return null;
        }
    }
}

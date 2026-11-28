// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using static Topwater.GitCore;

namespace Topwater;

/// <summary>
/// Holds the objects, commits and delta bases one command keeps for reuse, under a single byte budget per repository.
/// </summary>
/// <remarks>
/// An entry larger than a quarter of the budget is not kept, and the whole cache is dropped when the next entry would not
/// fit.
/// </remarks>
internal sealed class GitObjectCache(long budget = GitPack.CacheBytes)
{
    private readonly Dictionary<string, object> _items = new(StringComparer.Ordinal);
    private long _used;
    public static long Peak;  // The most any cache has held, for tests.

    public object? Get(string key) => this._items.TryGetValue(key, out var v) ? v : null;

    public void Put(string key, object value, long size)
    {
        if (size > budget / 4)
        {
            return;
        }

        if (this._used + size > budget) { this._items.Clear(); this._used = 0; }
        this._items[key] = value;
        this._used += size;
        if (this._used > Peak)
        {
            Peak = this._used;
        }
    }
}

/// <summary>
/// Signals a broken pack entry; the caller names the object it was looking for.
/// </summary>
internal sealed class GitPackCorrupt : Exception;

/// <summary>
/// Reads git packfiles (<c>.git/objects/pack/*.pack</c> with their version 2 <c>.idx</c>), as <c>git clone</c> and
/// <c>git gc</c> leave them.
/// </summary>
/// <remarks>
/// <para>
/// Packs are only read: new objects are still written loose.
/// </para>
/// <para>
/// A pack is input the agent controls, so both checksums are verified on load, every offset and size is checked, delta
/// chains are bounded and walked without recursion, and inflated sizes stay under the shell's string limit.
/// </para>
/// <para>
/// This is a port of python/src/topwater/commands/gitpack.py.
/// </para>
/// </remarks>
internal sealed class GitPack
{
    public const int MaxChain = 4096;  // The most deltas on top of one base; real git refuses to write chains deeper than 4095.
    public const int MaxPacks = 256;
    public const int MaxNames = 1_000_000;  // The most objects named by all the packs of one repository.
    public const long CacheBytes = 64 << 20;  // The bytes of object contents one repository keeps for reuse, across all its caches.
    private static readonly string?[] s_kinds = [null, "commit", "tree", "blob", "tag"];

    private readonly byte[] _pack;
    private readonly long _limit;
    private readonly Action _check;
    private readonly GitObjectCache _cache;
    private readonly string _path;
    private readonly string[] _names;
    public readonly Dictionary<string, long> Offsets = new(StringComparer.Ordinal);

    private static GitException BadPack(string path, string why, params (string, string)[] values) =>
        Fatal("badPack", ("path", path), ("why", Msg(why, values)));

    public int Count => this._names.Length;
    public string Path => this._path;

    public GitPack(string path, byte[] idx, byte[] pack, long limit, Action check, GitObjectCache cache)
    {
        this._pack = pack; this._limit = limit; this._check = check; this._cache = cache; this._path = path;
        var ipath = path[..^5] + ".idx";
        if (idx.Length < 1072 || idx[0] != 0xff || idx[1] != (byte)'t' || idx[2] != (byte)'O' || idx[3] != (byte)'c')
        {
            throw BadPack(ipath, "packBadSignature");
        }

        uint iver = BinaryPrimitives.ReadUInt32BigEndian(idx.AsSpan(4));
        if (iver != 2)
        {
            throw BadPack(ipath, "packBadVersion", ("version", iver.ToString()));
        }

        var fan = new long[256];
        for (int b = 0; b < 256; b++)
        {
            fan[b] = BinaryPrimitives.ReadUInt32BigEndian(idx.AsSpan(8 + 4 * b));
        }

        long n = fan[255];
        long large = idx.Length - 1072L - 28L * n;
        bool mono = true;
        for (int b = 0; b < 255; b++)
        {
            if (fan[b] > fan[b + 1])
            {
                mono = false;
            }
        }

        if (!mono || large < 0 || large % 8 != 0)
        {
            throw BadPack(ipath, "packTruncated");
        }

        if (!SHA1.HashData(idx.AsSpan(0, idx.Length - 20)).AsSpan().SequenceEqual(idx.AsSpan(idx.Length - 20)))
        {
            throw BadPack(ipath, "packBadChecksum");
        }

        if (pack.Length < 32 || pack[0] != (byte)'P' || pack[1] != (byte)'A' || pack[2] != (byte)'C' || pack[3] != (byte)'K')
        {
            throw BadPack(path, "packBadSignature");
        }

        uint version = BinaryPrimitives.ReadUInt32BigEndian(pack.AsSpan(4)), count = BinaryPrimitives.ReadUInt32BigEndian(pack.AsSpan(8));
        if (version is not (2 or 3))
        {
            throw BadPack(path, "packBadVersion", ("version", version.ToString()));
        }

        if (!SHA1.HashData(pack.AsSpan(0, pack.Length - 20)).AsSpan().SequenceEqual(pack.AsSpan(pack.Length - 20)))
        {
            throw BadPack(path, "packBadChecksum");
        }

        if (count != n || !idx.AsSpan(idx.Length - 40, 20).SequenceEqual(pack.AsSpan(pack.Length - 20)))
        {
            throw BadPack(path, "packNoMatch");
        }

        if (n * 2 > pack.Length - 32L)
        {
            throw BadPack(ipath, "packTooMany");  // Every entry takes at least two bytes.
        }

        int count32 = (int)n;
        this._names = new string[count32];
        long end = pack.Length - 20, bigCount = large / 8;
        int smallAt = 1032 + 24 * count32, bigAt = 1032 + 28 * count32;
        for (int i = 0; i < count32; i++)
        {
            if ((i & 1023) == 0)
            {
                this._check();
            }

            var name = Convert.ToHexString(idx, 1032 + 20 * i, 20).ToLowerInvariant();
            this._names[i] = name;
            int first = idx[1032 + 20 * i];
            if ((i > 0 && string.CompareOrdinal(name, this._names[i - 1]) <= 0) || fan[first] <= i || (first > 0 && fan[first - 1] > i))
            {
                throw BadPack(ipath, "packNotSorted");
            }

            long off = BinaryPrimitives.ReadUInt32BigEndian(idx.AsSpan(smallAt + 4 * i));
            if ((off & 0x80000000) != 0)
            {
                long k = off & 0x7FFFFFFF;
                if (k >= bigCount)
                {
                    throw BadPack(ipath, "packBadOffset");
                }

                ulong big = BinaryPrimitives.ReadUInt64BigEndian(idx.AsSpan(bigAt + 8 * (int)k));
                off = big > long.MaxValue ? -1 : (long)big;
            }
            if (off < 12 || off >= end)
            {
                throw BadPack(ipath, "packBadOffset");
            }

            this.Offsets[name] = off;
        }
    }

    public List<string> WithPrefix(string prefix)
    {
        int i = Array.BinarySearch(this._names, prefix, StringComparer.Ordinal);
        if (i < 0)
        {
            i = ~i;
        }

        var output = new List<string>();
        while (i < this._names.Length && this._names[i].StartsWith(prefix, StringComparison.Ordinal) && output.Count < 2)
        {
            output.Add(this._names[i++]);
        }

        return output;
    }

    /// <summary>
    /// Reads an object's kind and contents.
    /// </summary>
    /// <param name="sha">The object's id.</param>
    /// <returns>The object's kind and contents.</returns>
    /// <exception cref="GitPackCorrupt">The entry is broken. The caller still verifies the id.</exception>
    public (string Kind, byte[] Data) Read(string sha)
    {
        try { return this.Unpack(this.Offsets[sha]); }
        catch (IndexOutOfRangeException) { throw new GitPackCorrupt(); }
        catch (ArgumentException) { throw new GitPackCorrupt(); }
        catch (InvalidDataException) { throw new GitPackCorrupt(); }
    }

    private (string, byte[]) Unpack(long off)
    {
        var p = this._pack;
        var chain = new List<(long Entry, long Pos, long Size)>();  // Newest first.
        var seen = new HashSet<long>();
        string kind;
        byte[] data;
        while (true)
        {
            this._check();
            if (this._cache.Get(this._path + "\0" + off) is ValueTuple<string, byte[]> hit) { (kind, data) = hit; break; }
            if (!seen.Add(off) || chain.Count >= MaxChain)
            {
                throw new GitPackCorrupt();
            }

            long pos = off;
            int c = p[pos++];
            int typ = (c >> 4) & 7, shift = 4;
            long size = c & 15;
            while ((c & 0x80) != 0)
            {
                c = p[pos++];
                size |= (long)(c & 0x7F) << shift;
                shift += 7;
                if (shift > 70)
                {
                    throw new GitPackCorrupt();
                }
            }
            if (size < 0 || size > this._limit)
            {
                throw new GitPackCorrupt();
            }

            long baseOff;
            if (typ is >= 1 and <= 4)
            {
                kind = s_kinds[typ]!;
                data = this.Inflate(pos, size);
                this.Remember(off, kind, data);
                break;
            }
            if (typ == 6)  // An offset delta: the base is earlier in this pack.
            {
                c = p[pos++];
                long back = c & 0x7F;
                while ((c & 0x80) != 0)
                {
                    c = p[pos++];
                    back = ((back + 1) << 7) | (long)(c & 0x7F);
                    if (back > off)
                    {
                        throw new GitPackCorrupt();
                    }
                }
                baseOff = off - back;
                if (baseOff < 12 || baseOff >= off)
                {
                    throw new GitPackCorrupt();
                }
            }
            else if (typ == 7)  // A reference delta: the base is named by its id, in this pack.
            {
                if (pos + 20 > p.Length)
                {
                    throw new GitPackCorrupt();
                }

                if (!this.Offsets.TryGetValue(Convert.ToHexString(p, (int)pos, 20).ToLowerInvariant(), out baseOff))
                {
                    throw new GitPackCorrupt();
                }

                pos += 20;
            }
            else
            {
                throw new GitPackCorrupt();
            }

            chain.Add((off, pos, size));
            off = baseOff;
        }
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var (entry, pos, size) = chain[i];
            data = ApplyDelta(data, this.Inflate(pos, size), this._limit, this._check);
            this.Remember(entry, kind, data);
        }
        return (kind, data);
    }

    private byte[] Inflate(long pos, long size)
    {
        long end = this._pack.Length - 20;
        if (pos >= end)
        {
            throw new GitPackCorrupt();
        }

        using var z = new ZLibStream(new MemoryStream(this._pack, (int)pos, (int)(end - pos), false), CompressionMode.Decompress);
        var ms = new MemoryStream();
        var buf = new byte[65536];
        while (true)
        {
            this._check();
            // Never read more than one byte past the stated size.
            int want = (int)Math.Min(buf.Length, size + 1 - ms.Length);
            if (want <= 0)
            {
                throw new GitPackCorrupt();
            }

            int got = z.Read(buf, 0, want);
            if (got == 0)
            {
                break;
            }

            ms.Write(buf, 0, got);
        }
        if (ms.Length != size)
        {
            throw new GitPackCorrupt();
        }

        return ms.ToArray();
    }

    private void Remember(long off, string kind, byte[] data) => this._cache.Put(this._path + "\0" + off, (kind, data), data.Length);

    private static long Varint(byte[] d, ref int i)
    {
        long v = 0;
        int shift = 0;
        while (true)
        {
            int c = d[i++];
            v |= (long)(c & 0x7F) << shift;
            shift += 7;
            if ((c & 0x80) == 0)
            {
                return v < 0 ? throw new GitPackCorrupt() : v;
            }

            if (shift > 63)
            {
                throw new GitPackCorrupt();
            }
        }
    }

    /// <summary>
    /// Rebuilds an object from its base and a delta.
    /// </summary>
    /// <remarks>
    /// A delta is a header (the base size and the result size) followed by copy and insert steps.
    /// </remarks>
    /// <param name="baseData">The base object's contents.</param>
    /// <param name="delta">The delta.</param>
    /// <param name="limit">The largest result allowed, in bytes.</param>
    /// <param name="check">A callback run periodically during the work, so the caller can stop it.</param>
    /// <returns>The rebuilt object's contents.</returns>
    public static byte[] ApplyDelta(byte[] baseData, byte[] delta, long limit, Action check)
    {
        int i = 0;
        long src = Varint(delta, ref i), dst = Varint(delta, ref i);
        if (src != baseData.Length || dst < 0 || dst > limit)
        {
            throw new GitPackCorrupt();
        }

        var output = new byte[dst];
        long len = 0, steps = 0;
        int n = delta.Length;
        while (i < n)
        {
            if ((++steps & 0xFFF) == 0)
            {
                check();
            }

            int c = delta[i++];
            if ((c & 0x80) != 0)  // Copy from the base; each bit says whether an offset or size byte follows.
            {
                long off = 0, size = 0;
                for (int k = 0; k < 4; k++)
                {
                    if ((c & (1 << k)) != 0)
                    {
                        off |= (long)delta[i++] << (8 * k);
                    }
                }

                for (int k = 0; k < 3; k++)
                {
                    if ((c & (0x10 << k)) != 0)
                    {
                        size |= (long)delta[i++] << (8 * k);
                    }
                }

                if (size == 0)
                {
                    size = 0x10000;
                }

                if (off + size > baseData.Length || len + size > dst)
                {
                    throw new GitPackCorrupt();
                }

                Array.Copy(baseData, off, output, len, size);
                len += size;
            }
            else if (c != 0)  // Insert the next c bytes of the delta.
            {
                if (i + c > n || len + c > dst)
                {
                    throw new GitPackCorrupt();
                }

                Array.Copy(delta, i, output, len, c);
                i += c;
                len += c;
            }
            else
            {
                throw new GitPackCorrupt();
            }
        }
        if (len != dst)
        {
            throw new GitPackCorrupt();
        }

        return output;
    }
}

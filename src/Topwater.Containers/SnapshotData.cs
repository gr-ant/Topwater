// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Topwater.Containers;

/// <summary>
/// One file, directory or symbolic link (<see cref="LinkTarget"/>) of a snapshot. <see cref="Data"/> is <see langword="null"/>
/// for a directory. <see cref="HardLink"/> is the path of the same file's earlier name, when the file has several names.
/// </summary>
internal sealed record FileItem(string Path, bool IsDirectory, int Mode, string Owner, DateTime Mtime, byte[]? Data = null, bool Binary = false, long? ReportedSize = null,
    string? LinkTarget = null, string? HardLink = null)
{
    public bool SameContent(FileItem other) =>
        this.IsDirectory == other.IsDirectory && this.Mode == other.Mode && this.Owner == other.Owner
        && this.LinkTarget == other.LinkTarget && this.HardLink == other.HardLink && (this.IsDirectory || this.Data.AsSpan().SequenceEqual(other.Data));
}

/// <summary>
/// A snapshot opened through its saved format (<c>manifest.json</c> plus blobs; see <see cref="ShellSnapshot.Save"/>).
/// </summary>
/// <remarks>
/// This package reads and builds snapshots only this way. The versioned format is the contract, so the core library needs
/// no internals exposed, and everything this package builds goes back through <see cref="ShellSnapshot.Load"/> and its
/// checks for untrusted input.
/// </remarks>
internal sealed class SnapshotData
{
    public required JsonObject Manifest { get; init; }
    /// <summary>
    /// Gets the entries keyed by path, in ordinal order (so parents come before their children).
    /// </summary>
    public required SortedDictionary<string, FileItem> Files { get; init; }

    public string User => (string)this.Manifest["user"]!;
    public string Cwd => (string)this.Manifest["cwd"]!;

    public static SnapshotData Read(ShellSnapshot snapshot)
    {
        var ms = new MemoryStream();
        snapshot.Save(ms);
        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        JsonObject manifest;
        using (var s = zip.GetEntry("manifest.json")!.Open())
        {
            manifest = JsonNode.Parse(s)!.AsObject();
        }

        var files = new SortedDictionary<string, FileItem>(StringComparer.Ordinal);
        var blobs = new Dictionary<string, byte[]>();
        foreach (var f in manifest["files"]!.AsArray())
        {
            var path = (string)f!["path"]!;
            bool dir = (string)f["type"]! == "dir";
            byte[]? data = null;
            if (!dir)
            {
                var blob = (string?)f["blob"];
                if (blob == null)
                {
                    data = [];
                }
                else if (!blobs.TryGetValue(blob, out data))
                {
                    var raw = new MemoryStream();
                    using (var s = zip.GetEntry("blobs/" + blob)!.Open())
                    {
                        s.CopyTo(raw);
                    }

                    blobs[blob] = data = raw.ToArray();
                }
            }
            files[path] = new FileItem(path, dir, Convert.ToInt32((string)f["mode"]!, 8), (string)f["owner"]!,
                DateTime.Parse((string)f["mtime"]!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
                data, (bool?)f["binary"] ?? false, (long?)f["reportedSize"], (string?)f["target"], (string?)f["link"]);
        }
        manifest.Remove("files");
        return new SnapshotData { Manifest = manifest, Files = files };
    }

    /// <summary>
    /// Returns a fresh machine for <paramref name="user"/>: what a new <see cref="Shell"/> holds before the agent does anything.
    /// </summary>
    /// <param name="user">The user name.</param>
    /// <param name="hostname">The host name.</param>
    /// <returns>The snapshot data of a new shell.</returns>
    public static SnapshotData Default(string user, string hostname) =>
        Read(new Shell(new ShellOptions { User = user, Hostname = hostname }).Snapshot());

    /// <summary>
    /// Writes this as a saved snapshot and loads it back with <paramref name="limits"/>, so the format checks and the limits apply.
    /// </summary>
    /// <param name="limits">The options whose limits the load enforces.</param>
    /// <returns>The loaded snapshot.</returns>
    public ShellSnapshot ToSnapshot(ShellOptions limits)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var written = new HashSet<string>(StringComparer.Ordinal);
            var files = new JsonArray();
            bool links = false;
            foreach (var f in this.Files.Values)
            {
                var entry = new JsonObject
                {
                    ["path"] = f.Path, ["type"] = f.IsDirectory ? "dir" : f.LinkTarget != null ? "symlink" : "file",
                    ["mode"] = Convert.ToString(f.Mode, 8).PadLeft(4, '0'), ["owner"] = f.Owner,
                    ["mtime"] = f.Mtime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
                };
                if (f.LinkTarget != null)
                {
                    entry["target"] = f.LinkTarget;
                }

                if (f.HardLink != null && this.Files.TryGetValue(f.HardLink, out var first) && !first.IsDirectory && first.HardLink == null && string.CompareOrdinal(first.Path, f.Path) < 0)
                {
                    entry["link"] = f.HardLink; // Otherwise its first name is gone or comes later, so it is saved as a file of its own.
                }

                links |= entry["target"] != null || entry["link"] != null;
                if (!f.IsDirectory && f.LinkTarget == null)
                {
                    entry["size"] = f.Data!.Length;
                    if (f.Binary)
                    {
                        entry["binary"] = true;
                    }

                    if (f.ReportedSize != null)
                    {
                        entry["reportedSize"] = f.ReportedSize;
                    }

                    if (f.Data.Length > 0)
                    {
                        var blob = Convert.ToHexString(SHA256.HashData(f.Data)).ToLowerInvariant();
                        entry["blob"] = blob;
                        if (written.Add(blob))
                        {
                            using (var s = zip.CreateEntry("blobs/" + blob, CompressionLevel.Fastest).Open())
                            {
                                s.Write(f.Data);
                            }
                        }
                    }
                }
                files.Add(entry);
            }
            var manifest = (JsonObject)this.Manifest.DeepClone();
            manifest["files"] = files;
            if (links)
            {
                manifest["version"] = 2; // Links need format version 2.
            }

            using var m = zip.CreateEntry("manifest.json", CompressionLevel.Fastest).Open();
            using var w = new Utf8JsonWriter(m);
            manifest.WriteTo(w);
        }
        ms.Position = 0;
        return ShellSnapshot.Load(ms, limits);
    }

    // ---------- variables (the manifest's "variables" list) ----------

    public IEnumerable<JsonObject> Variables => this.Manifest["variables"]?.AsArray().Select(v => v!.AsObject()) ?? [];

    public JsonObject? Variable(string name) => this.Variables.FirstOrDefault(v => (string?)v["name"] == name);

    /// <summary>
    /// Sets an exported scalar variable, replacing whatever already had the name.
    /// </summary>
    /// <param name="name">The variable name.</param>
    /// <param name="value">The value.</param>
    public void SetExported(string name, string value)
    {
        var list = this.Manifest["variables"] as JsonArray ?? (JsonArray)(this.Manifest["variables"] = new JsonArray());
        if (this.Variable(name) is { } old)
        {
            list.Remove(old);
        }

        list.Add(new JsonObject { ["name"] = name, ["value"] = value, ["exported"] = true });
    }

    /// <summary>
    /// Returns the text of a file, decoded as UTF-8.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <returns>The text, or <see langword="null"/> when <paramref name="path"/> is not a file here.</returns>
    public string? Text(string path) => this.Files.TryGetValue(path, out var f) && !f.IsDirectory ? Encoding.UTF8.GetString(f.Data!) : null;

    /// <summary>
    /// Removes <paramref name="path"/> and everything below it.
    /// </summary>
    /// <param name="path">The path to remove.</param>
    public void RemoveTree(string path)
    {
        foreach (var p in this.Files.Keys.Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal)).ToList())
        {
            this.Files.Remove(p);
        }
    }

}

/// <summary>
/// An account read from an <c>/etc/passwd</c> file.
/// </summary>
internal sealed record Account(string Name, int Uid, int Gid, string Gecos, string Home, string Shell)
{
    public static List<Account> ParsePasswd(string? text)
    {
        var list = new List<Account>();
        foreach (var line in (text ?? "").Split('\n'))
        {
            var p = line.Split(':');
            if (p.Length == 7 && p[0].Length > 0 && int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
                && int.TryParse(p[3], NumberStyles.None, CultureInfo.InvariantCulture, out var gid))
            {
                list.Add(new(p[0], uid, gid, p[4], p[5], p[6]));
            }
        }
        return list;
    }

    /// <summary>
    /// Reads the name and group ID of each group in an <c>/etc/group</c> file.
    /// </summary>
    /// <param name="text">The file's text, or <see langword="null"/> for none.</param>
    /// <returns>The groups' names and IDs.</returns>
    public static List<(string Name, int Gid)> ParseGroup(string? text)
    {
        var list = new List<(string, int)>();
        foreach (var line in (text ?? "").Split('\n'))
        {
            var p = line.Split(':');
            if (p.Length >= 3 && p[0].Length > 0 && int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out var gid))
            {
                list.Add((p[0], gid));
            }
        }
        return list;
    }
}

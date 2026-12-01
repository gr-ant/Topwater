// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Topwater.PowerShell;

internal sealed partial class Evaluator
{
    // ---------- binding ----------

    /// <summary>
    /// Describes one parameter of a cmdlet: its name, its position (or -1), whether it is a switch, whether it collects the
    /// remaining positional arguments, and its other names.
    /// </summary>
    private sealed record Param(string Name, int Position = -1, bool Switch = false, bool Rest = false, params string[] Aliases);

    private delegate Task CmdletBody(Evaluator e, Bound b, List<object?>? input, List<object?> output);

    private sealed record Cmdlet(string Name, Param[] Params, CmdletBody Run);

    /// <summary>
    /// Holds a cmdlet's bound parameters.
    /// </summary>
    private sealed class Bound(string name, Evaluator e)
    {
        public string Name { get; } = name;

        public Dictionary<string, object?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? ErrorAction { get; set; }

        public bool Has(string p) => this.Values.ContainsKey(p);

        public object? Get(string p) => this.Values.GetValueOrDefault(p);

        public bool Flag(string p) => this.Values.TryGetValue(p, out var v) && ToBool(v);

        public IEnumerable<object?> List(string p) => this.Values.TryGetValue(p, out var v) ? e.Enumerate(v) : [];
    }

    private static readonly string[] s_commonSwitches = ["Verbose", "Debug", "WhatIf", "Confirm"];

    private Bound Bind(Cmdlet cmdlet, List<RawArg> args)
    {
        var bound = new Bound(cmdlet.Name, this);
        var positional = new List<object?>();
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Name == null)
            {
                positional.Add(a.Value);
                continue;
            }

            if ("ErrorAction".StartsWith(a.Name, StringComparison.OrdinalIgnoreCase) && a.Name.Length > 1 || a.Name.Equals("ea", StringComparison.OrdinalIgnoreCase))
            {
                bound.ErrorAction = this.ToStr(a.HasValue ? a.Value : i + 1 < args.Count ? args[++i].Value : null);
                continue;
            }

            if (s_commonSwitches.Any(s => s.Equals(a.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var matches = cmdlet.Params.Where(p => p.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase) || p.Aliases.Any(x => x.Equals(a.Name, StringComparison.OrdinalIgnoreCase))).ToList();
            if (matches.Count == 0)
            {
                matches = cmdlet.Params.Where(p => p.Name.StartsWith(a.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (matches.Count != 1)
            {
                throw new PsError(cmdlet.Name, matches.Count == 0
                    ? $"A parameter cannot be found that matches parameter name '{a.Name}'."
                    : $"Parameter cannot be processed because the parameter name '{a.Name}' is ambiguous. Possible matches include: {string.Join(" ", matches.Select(m => "-" + m.Name))}.");
            }

            var p = matches[0];
            if (p.Switch)
            {
                bound.Values[p.Name] = !a.HasValue || ToBool(a.Value);
            }
            else if (a.HasValue)
            {
                bound.Values[p.Name] = a.Value;
            }
            else if (i + 1 < args.Count && args[i + 1].Name == null)
            {
                bound.Values[p.Name] = args[++i].Value;
            }
            else
            {
                throw new PsError(cmdlet.Name, $"Missing an argument for parameter '{p.Name}'. Specify a parameter of type 'System.Object' and try again.");
            }
        }

        int next = 0;
        foreach (var p in cmdlet.Params.Where(p => p.Position >= 0).OrderBy(p => p.Position))
        {
            if (next >= positional.Count)
            {
                break;
            }

            if (bound.Has(p.Name))
            {
                continue;
            }

            if (p.Rest)
            {
                bound.Values[p.Name] = positional.Skip(next).SelectMany(this.Enumerate).ToArray();
                next = positional.Count;
                break;
            }

            bound.Values[p.Name] = positional[next++];
        }

        if (next < positional.Count)
        {
            throw new PsError(cmdlet.Name, $"A positional parameter cannot be found that accepts argument '{this.ToStr(positional[next])}'.");
        }

        return bound;
    }

    // ---------- the cmdlet table ----------

    private static readonly Dictionary<string, string> s_aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["?"] = "Where-Object",
        ["where"] = "Where-Object",
        ["%"] = "ForEach-Object",
        ["foreach"] = "ForEach-Object",
        ["select"] = "Select-Object",
        ["measure"] = "Measure-Object",
        ["group"] = "Group-Object",
        ["gci"] = "Get-ChildItem",
        ["dir"] = "Get-ChildItem",
        ["gc"] = "Get-Content",
        ["type"] = "Get-Content",
        ["gi"] = "Get-Item",
        ["ni"] = "New-Item",
        ["ri"] = "Remove-Item",
        ["del"] = "Remove-Item",
        ["erase"] = "Remove-Item",
        ["cpi"] = "Copy-Item",
        ["copy"] = "Copy-Item",
        ["mi"] = "Move-Item",
        ["move"] = "Move-Item",
        ["gl"] = "Get-Location",
        ["pwd"] = "Get-Location",
        ["sl"] = "Set-Location",
        ["cd"] = "Set-Location",
        ["chdir"] = "Set-Location",
        ["echo"] = "Write-Output",
        ["sls"] = "Select-String",
        ["ft"] = "Format-Table",
        ["fl"] = "Format-List",
    };

    private static readonly Dictionary<string, Cmdlet> s_cmdlets = new Cmdlet[]
    {
        new("Get-ChildItem", [new("Path", 0, Aliases: "LiteralPath"), new("Filter", 1), new("Recurse", Switch: true), new("File", Switch: true), new("Directory", Switch: true), new("Name", Switch: true), new("Force", Switch: true), new("Depth")], GetChildItemAsync),
        new("Get-Item", [new("Path", 0, Aliases: "LiteralPath"), new("Force", Switch: true)], GetItemAsync),
        new("Get-Content", [new("Path", 0, Aliases: ["LiteralPath", "FullName"]), new("Raw", Switch: true), new("TotalCount", Aliases: ["First", "Head"]), new("Tail", Aliases: "Last"), new("Encoding")], GetContentAsync),
        new("Set-Content", [new("Path", 0, Aliases: "LiteralPath"), new("Value", 1), new("NoNewline", Switch: true), new("Force", Switch: true), new("Encoding")], (e, b, i, o) => e.SetContentAsync(b, i, append: false)),
        new("Add-Content", [new("Path", 0, Aliases: "LiteralPath"), new("Value", 1), new("NoNewline", Switch: true), new("Force", Switch: true), new("Encoding")], (e, b, i, o) => e.SetContentAsync(b, i, append: true)),
        new("Out-File", [new("FilePath", 0, Aliases: ["Path", "LiteralPath"]), new("Append", Switch: true), new("InputObject"), new("NoNewline", Switch: true), new("Force", Switch: true), new("Encoding")], OutFileAsync),
        new("New-Item", [new("Path", 0), new("ItemType", Aliases: "Type"), new("Value"), new("Name"), new("Force", Switch: true)], NewItemAsync),
        new("Remove-Item", [new("Path", 0, Aliases: "LiteralPath"), new("Recurse", Switch: true), new("Force", Switch: true)], RemoveItemAsync),
        new("Copy-Item", [new("Path", 0, Aliases: "LiteralPath"), new("Destination", 1), new("Recurse", Switch: true), new("Force", Switch: true)], (e, b, i, o) => e.CopyOrMoveAsync(b, move: false)),
        new("Move-Item", [new("Path", 0, Aliases: "LiteralPath"), new("Destination", 1), new("Force", Switch: true)], (e, b, i, o) => e.CopyOrMoveAsync(b, move: true)),
        new("Test-Path", [new("Path", 0, Aliases: "LiteralPath"), new("PathType")], TestPathAsync),
        new("Get-Location", [], GetLocationAsync),
        new("Set-Location", [new("Path", 0, Aliases: "LiteralPath")], SetLocationAsync),
        new("Join-Path", [new("Path", 0), new("ChildPath", 1), new("AdditionalChildPath", 2, Rest: true)], JoinPathAsync),
        new("Split-Path", [new("Path", 0), new("Parent", Switch: true), new("Leaf", Switch: true), new("LeafBase", Switch: true), new("Extension", Switch: true)], SplitPathAsync),
        new("Write-Output", [new("InputObject", 0, Rest: true), new("NoEnumerate", Switch: true)], WriteOutputAsync),
        new("Write-Host", [new("Object", 0, Rest: true), new("NoNewline", Switch: true), new("Separator"), new("ForegroundColor"), new("BackgroundColor")], WriteHostAsync),
        new("Write-Error", [new("Message", 0, Rest: true)], WriteErrorAsync),
        new("Write-Warning", [new("Message", 0)], WriteWarningAsync),
        new("Write-Verbose", [new("Message", 0)], NothingAsync),
        new("Write-Debug", [new("Message", 0)], NothingAsync),
        new("Out-Null", [new("InputObject")], NothingAsync),
        new("Where-Object", [new("Property", 0), new("Value", 1), new("FilterScript"), .. CompareSwitches()], WhereObjectAsync),
        new("ForEach-Object", [new("Process", 0), new("MemberName"), new("Begin"), new("End")], ForEachObjectAsync),
        new("Select-Object", [new("Property", 0), new("First"), new("Last"), new("Skip"), new("ExpandProperty"), new("Unique", Switch: true)], SelectObjectAsync),
        new("Sort-Object", [new("Property", 0), new("Descending", Switch: true), new("Unique", Switch: true)], SortObjectAsync),
        new("Measure-Object", [new("Property", 0), new("Sum", Switch: true), new("Average", Switch: true), new("Maximum", Switch: true), new("Minimum", Switch: true)], MeasureObjectAsync),
        new("Group-Object", [new("Property", 0)], GroupObjectAsync),
        new("ConvertTo-Json", [new("InputObject", 0), new("Depth"), new("Compress", Switch: true), new("AsArray", Switch: true)], ConvertToJsonAsync),
        new("ConvertFrom-Json", [new("InputObject", 0), new("AsHashtable", Switch: true), new("Depth")], ConvertFromJsonAsync),
        new("Out-String", [new("InputObject"), new("Stream", Switch: true), new("Width")], OutStringAsync),
        new("Select-String", [new("Pattern", 0), new("Path", 1), new("SimpleMatch", Switch: true), new("CaseSensitive", Switch: true), new("NotMatch", Switch: true), new("InputObject")], SelectStringAsync),
        new("Format-Table", [new("Property", 0), new("AutoSize", Switch: true), new("Wrap", Switch: true), new("HideTableHeaders", Switch: true)], (e, b, i, o) => e.FormatAsync(b, i, o, list: false)),
        new("Format-List", [new("Property", 0)], (e, b, i, o) => e.FormatAsync(b, i, o, list: true)),
    }.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<Param> CompareSwitches() =>
        new[] { "EQ", "NE", "GT", "GE", "LT", "LE", "Like", "NotLike", "Match", "NotMatch", "Contains", "In" }.Select(n => new Param(n, Switch: true));

    private static Task NothingAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output) => Task.CompletedTask;

    // ---------- paths and items ----------

    /// <summary>
    /// Makes a path absolute against pwsh's own location; a leading <c>~</c> is the machine's home directory.
    /// </summary>
    internal string FullPath(string path)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
        {
            path = this._env.GetValueOrDefault("HOME", "/") + path[1..];
        }

        return this._shell.Fs.NormalizePhysical(this._location, path);
    }

    /// <summary>
    /// Resolves a cmdlet's paths, with wildcards in the last part of each; a path that matches nothing is an error.
    /// </summary>
    private List<string> Resolve(Bound b, IEnumerable<object?> paths)
    {
        var result = new List<string>();
        foreach (var p in paths)
        {
            string text = p is PsObject item && item.Get("FullName") is string full ? full : this.ToStr(p);
            string abs = this.FullPath(text);
            string leaf = VirtualFileSystem.GetName(abs);
            if (HasWildcard(leaf) && !this._shell.Fs.Exists(abs))
            {
                string dir = VirtualFileSystem.GetParent(abs);
                var re = this.Wildcard(leaf, caseSensitive: true);
                if (this._shell.Fs.IsDirectory(dir))
                {
                    result.AddRange(this._shell.Fs.List(dir).Where(n => re.IsMatch(n)).Select(n => dir.TrimEnd('/') + "/" + n));
                }

                continue;
            }

            if (!this._shell.Fs.Exists(abs))
            {
                this.WriteError(b.Name, $"Cannot find path '{abs}' because it does not exist.", b.ErrorAction);
                continue;
            }

            result.Add(abs);
        }

        return result;
    }

    private PsObject Item(string abs)
    {
        var st = this._shell.Fs.Stat(abs);
        string name = VirtualFileSystem.GetName(abs);
        var o = new PsObject(false) { Kind = st.IsDirectory ? "Directory" : "File", Text = abs };
        o.Set("Name", name);
        o.Set("FullName", abs);
        if (!st.IsDirectory)
        {
            o.Set("Length", st.Size);
        }

        o.Set("LastWriteTime", st.Modified);
        o.Set("UnixMode", VirtualFileSystem.FormatMode(st));
        o.Set("User", st.Owner);
        o.Set("PSIsContainer", st.IsDirectory);
        int dot = name.LastIndexOf('.');
        o.Set("Extension", dot > 0 && !st.IsDirectory ? name[dot..] : "");
        o.Set("BaseName", dot > 0 && !st.IsDirectory ? name[..dot] : name);
        o.Set(st.IsDirectory ? "Parent" : "DirectoryName", VirtualFileSystem.GetParent(abs));
        this.Charge(256);
        return o;
    }

    /// <summary>
    /// Runs a file system call of a cmdlet; a refusal or failure (no such directory, permission, a mount that won't take
    /// the data) becomes the cmdlet's error. A mount's file or directory that isn't fetched yet is fetched, as the shell
    /// does after a command, and the call runs once more.
    /// </summary>
    private async Task<bool> TryAsync(Bound b, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (ShellException) when (this._shell.MountTable.Items.Any(m => m.HasMisses))
        {
            await this._shell.MountTable.AfterAsync().ConfigureAwait(false);
        }

        try
        {
            action();
            return true;
        }
        catch (ShellException ex)
        {
            this.WriteError(b.Name, ex.Message, b.ErrorAction);
            return false;
        }
    }

    internal void WriteFile(string path, string text, bool append)
    {
        string abs = this.FullPath(path);
        try
        {
            if (append)
            {
                this._shell.Fs.AppendAllText(abs, text);
            }
            else
            {
                this._shell.Fs.WriteAllText(abs, text);
            }
        }
        catch (ShellException ex)
        {
            this.WriteError("Out-File", ex.Message);
        }
    }

    private static async Task GetChildItemAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var paths = b.Has("Path") ? b.List("Path") : input?.Count > 0 ? input : ["."];
        var filter = b.Get("Filter") is { } f ? e.Wildcard(e.ToStr(f), caseSensitive: true) : null;
        int depth = b.Has("Depth") ? (int)ToLong(b.Get("Depth")) : b.Flag("Recurse") ? int.MaxValue : 0;
        foreach (var root in e.Resolve(b, paths))
        {
            if (!e._shell.Fs.IsDirectory(root))
            {
                output.Add(b.Flag("Name") ? VirtualFileSystem.GetName(root) : e.Item(root));
                continue;
            }

            var stack = new Stack<(string Dir, int Level)>();
            stack.Push((root, 0));
            var ordered = new List<(string Dir, List<string> Names, int Level)>();
            while (stack.Count > 0)
            {
                var (dir, level) = stack.Pop();
                IReadOnlyList<string> names = [];
                if (!await e.TryAsync(b, () => names = e._shell.Fs.List(dir)).ConfigureAwait(false))
                {
                    continue;
                }

                var shown = names.Where(n => b.Flag("Force") || !n.StartsWith('.')).ToList();
                foreach (var n in shown)
                {
                    e.CountStep();
                    string full = dir.TrimEnd('/') + "/" + n;
                    bool isDir = e._shell.Fs.IsDirectory(full, follow: false);
                    bool wanted = (filter == null || filter.IsMatch(n)) && (!b.Flag("File") || !isDir) && (!b.Flag("Directory") || isDir);
                    if (wanted)
                    {
                        e.Emit(output, b.Flag("Name") ? full[(root.TrimEnd('/').Length + 1)..] : e.Item(full));
                    }
                }

                foreach (var n in shown.AsEnumerable().Reverse())
                {
                    string full = dir.TrimEnd('/') + "/" + n;
                    if (level < depth && e._shell.Fs.IsDirectory(full, follow: false))
                    {
                        stack.Push((full, level + 1));
                    }
                }
            }
        }
    }

    private static Task GetItemAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        foreach (var p in e.Resolve(b, b.Has("Path") ? b.List("Path") : input ?? []))
        {
            e.Emit(output, e.Item(p));
        }

        return Task.CompletedTask;
    }

    private static async Task GetContentAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        foreach (var p in e.Resolve(b, b.Has("Path") ? b.List("Path") : input ?? []))
        {
            if (e._shell.Fs.IsDirectory(p))
            {
                e.WriteError(b.Name, $"Unable to get content because it is a directory: '{p}'. Please use 'Get-ChildItem' instead.", b.ErrorAction);
                continue;
            }

            string text = "";
            if (!await e.TryAsync(b, () =>
            {
                e.CheckLength(e._shell.Fs.Stat(p).Size);
                text = e._shell.Fs.ReadAllText(p);
            }).ConfigureAwait(false))
            {
                continue;
            }

            e.Str(text);
            if (b.Flag("Raw"))
            {
                e.Emit(output, text);
                continue;
            }

            e.Charge(2L * text.Length); // The lines are copies of the text.
            var lines = Lines(text);
            if (b.Has("TotalCount"))
            {
                lines = lines.Take((int)Math.Max(0, ToLong(b.Get("TotalCount")))).ToList();
            }

            if (b.Has("Tail"))
            {
                lines = lines.Skip(Math.Max(0, lines.Count - (int)ToLong(b.Get("Tail")))).ToList();
            }

            foreach (var line in lines)
            {
                e.Emit(output, line);
            }
        }
    }

    internal static List<string> Lines(string text)
    {
        var lines = text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    private async Task SetContentAsync(Bound b, List<object?>? input, bool append)
    {
        var values = b.Has("Value") ? b.List("Value").ToList() : input ?? [];
        string text = this.JoinText(values, "", b.Flag("NoNewline") ? "" : "\n");
        this.Str(text);
        foreach (var p in b.List("Path"))
        {
            string abs = this.FullPath(this.ToStr(p));
            await this.TryAsync(b, () =>
            {
                if (append)
                {
                    this._shell.Fs.AppendAllText(abs, text);
                }
                else
                {
                    this._shell.Fs.WriteAllText(abs, text);
                }
            }).ConfigureAwait(false);
        }
    }

    private static async Task OutFileAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var items = b.Has("InputObject") ? b.List("InputObject").ToList() : input ?? [];
        string text = e.FormatText(items);
        if (b.Flag("NoNewline"))
        {
            text = text.TrimEnd('\n');
        }

        string abs = e.FullPath(e.ToStr(b.Get("FilePath")));
        await e.TryAsync(b, () =>
        {
            if (b.Flag("Append"))
            {
                e._shell.Fs.AppendAllText(abs, text);
            }
            else
            {
                e._shell.Fs.WriteAllText(abs, text);
            }
        }).ConfigureAwait(false);
    }

    private static async Task NewItemAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        string type = e.ToStr(b.Get("ItemType") ?? "File");
        foreach (var p in b.Has("Path") ? b.List("Path") : ["."])
        {
            string abs = e.FullPath(e.ToStr(p));
            if (b.Get("Name") is { } name)
            {
                abs = e.FullPath(abs.TrimEnd('/') + "/" + e.ToStr(name));
            }

            bool dir = type.Equals("Directory", StringComparison.OrdinalIgnoreCase);
            if (!dir && !type.Equals("File", StringComparison.OrdinalIgnoreCase))
            {
                e.WriteError(b.Name, $"The item type '{type}' is not supported; use File or Directory.", b.ErrorAction);
                continue;
            }

            if (e._shell.Fs.Exists(abs) && !(b.Flag("Force") && (dir == e._shell.Fs.IsDirectory(abs))))
            {
                e.WriteError(b.Name, $"An item with the specified name {abs} already exists.", b.ErrorAction);
                continue;
            }

            bool made = await e.TryAsync(b, () =>
            {
                if (dir)
                {
                    e._shell.Fs.CreateDirectory(abs, parents: true);
                    return;
                }

                if (b.Flag("Force"))
                {
                    e._shell.Fs.CreateDirectory(VirtualFileSystem.GetParent(abs), parents: true);
                }

                e._shell.Fs.WriteAllText(abs, b.Get("Value") is { } v ? e.ToStr(v) : "");
            }).ConfigureAwait(false);
            if (made)
            {
                e.Emit(output, e.Item(abs));
            }
        }
    }

    private static async Task RemoveItemAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        foreach (var p in e.Resolve(b, b.Has("Path") ? b.List("Path") : input ?? []))
        {
            if (e._shell.Fs.IsDirectory(p, follow: false) && !b.Flag("Recurse") && e._shell.Fs.List(p).Count > 0)
            {
                e.WriteError(b.Name, $"The directory {p} is not empty, and -Recurse was not given.", b.ErrorAction);
                continue;
            }

            await e.TryAsync(b, () => e._shell.Fs.Delete(p, recursive: true)).ConfigureAwait(false);
        }
    }

    private async Task CopyOrMoveAsync(Bound b, bool move)
    {
        string dest = this.FullPath(this.ToStr(b.Get("Destination") ?? "."));
        foreach (var p in this.Resolve(b, b.List("Path")))
        {
            string target = this._shell.Fs.IsDirectory(dest) ? dest.TrimEnd('/') + "/" + VirtualFileSystem.GetName(p) : dest;
            await this.TryAsync(b, () =>
            {
                if (move)
                {
                    this._shell.Fs.Move(p, target);
                }
                else if (this._shell.Fs.IsDirectory(p) && !b.Flag("Recurse"))
                {
                    this._shell.Fs.CreateDirectory(target, parents: false);
                }
                else
                {
                    this._shell.Fs.Copy(p, target);
                }
            }).ConfigureAwait(false);
        }
    }

    private static Task TestPathAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        string type = e.ToStr(b.Get("PathType") ?? "Any");
        foreach (var p in b.Has("Path") ? b.List("Path") : input ?? [])
        {
            string abs = e.FullPath(e.ToStr(p));
            IEnumerable<string> found = HasWildcard(VirtualFileSystem.GetName(abs)) && e._shell.Fs.IsDirectory(VirtualFileSystem.GetParent(abs))
                ? e._shell.Fs.List(VirtualFileSystem.GetParent(abs)).Where(n => e.Wildcard(VirtualFileSystem.GetName(abs), true).IsMatch(n)).Select(n => VirtualFileSystem.GetParent(abs).TrimEnd('/') + "/" + n)
                : e._shell.Fs.Exists(abs) ? [abs] : [];
            e.Emit(output, found.Any(f => type.ToLowerInvariant() switch
            {
                "leaf" => !e._shell.Fs.IsDirectory(f),
                "container" => e._shell.Fs.IsDirectory(f),
                _ => true,
            }));
        }

        return Task.CompletedTask;
    }

    private static Task GetLocationAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var o = new PsObject(false) { Kind = "Path", Text = e._location };
        o.Set("Path", e._location);
        e.Emit(output, o);
        return Task.CompletedTask;
    }

    private static Task SetLocationAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        string abs = e.FullPath(e.ToStr(b.Get("Path") ?? "~"));
        if (!e._shell.Fs.IsDirectory(abs))
        {
            throw new PsError(b.Name, $"Cannot find path '{abs}' because it does not exist.");
        }

        e._location = abs;
        return Task.CompletedTask;
    }

    private static Task JoinPathAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var parts = new[] { b.Get("Path"), b.Get("ChildPath") }.Concat(b.List("AdditionalChildPath")).Where(p => p != null).Select(e.ToStr).ToList();
        string joined = parts.Count == 0 ? "" : parts.Skip(1).Aggregate(parts[0], (acc, p) => acc.TrimEnd('/') + "/" + p.TrimStart('/'));
        e.Emit(output, e.Str(joined));
        return Task.CompletedTask;
    }

    private static Task SplitPathAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        foreach (var p in b.Has("Path") ? b.List("Path") : input ?? [])
        {
            string path = e.ToStr(p).TrimEnd('/');
            int slash = path.LastIndexOf('/');
            string leaf = slash >= 0 ? path[(slash + 1)..] : path;
            int dot = leaf.LastIndexOf('.');
            e.Emit(output, b.Flag("Leaf") ? leaf
                : b.Flag("LeafBase") ? (dot > 0 ? leaf[..dot] : leaf)
                : b.Flag("Extension") ? (dot > 0 ? leaf[dot..] : "")
                : slash > 0 ? path[..slash] : slash == 0 ? "/" : "");
        }

        return Task.CompletedTask;
    }

    // ---------- output ----------

    private static Task WriteOutputAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        foreach (var item in b.Has("InputObject") ? b.List("InputObject") : input ?? [])
        {
            e.Emit(output, item);
        }

        return Task.CompletedTask;
    }

    private static Task WriteHostAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        string sep = b.Get("Separator") is { } s ? e.ToStr(s) : " ";
        var items = b.Has("Object") ? b.List("Object") : input ?? [];
        string text = e.JoinText(items, sep, "");
        e._ctx.Stdout.Write(b.Flag("NoNewline") ? text : text + "\n");
        return Task.CompletedTask;
    }

    private static Task WriteErrorAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        e.WriteError(b.Name, e.JoinText(b.List("Message"), " ", ""), b.ErrorAction);
        return Task.CompletedTask;
    }

    private static Task WriteWarningAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        e._ctx.Stdout.Write($"WARNING: {e.ToStr(b.Get("Message"))}\n");
        return Task.CompletedTask;
    }

    private static Task OutStringAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var items = b.Has("InputObject") ? b.List("InputObject").ToList() : input ?? [];
        if (b.Flag("Stream"))
        {
            foreach (var line in Lines(e.FormatText(items)))
            {
                e.Emit(output, line);
            }
        }
        else
        {
            e.Emit(output, e.Str(e.FormatText(items)));
        }

        return Task.CompletedTask;
    }

    private async Task FormatAsync(Bound b, List<object?>? input, List<object?> output, bool list)
    {
        var items = input ?? [];
        if (b.Has("Property"))
        {
            var selected = new List<object?>();
            foreach (var item in items)
            {
                selected.Add(await this.SelectPropertiesAsync(item, b.List("Property").ToList()).ConfigureAwait(false));
            }

            items = selected;
        }

        foreach (var line in Lines(this.FormatText(items, list ? "list" : "table")))
        {
            this.Emit(output, line);
        }
    }

    // ---------- objects ----------

    /// <summary>
    /// Runs a script block for one pipeline item, in the current scope with <c>$_</c> set, as <c>ForEach-Object</c> does.
    /// </summary>
    internal async Task<List<object?>> RunWithItemAsync(ScriptBlockValue sb, object? item)
    {
        this.CountStep();
        bool had = this._scope.Variables.TryGetValue("_", out var saved);
        this._scope.Variables["_"] = item;
        var output = new List<object?>();
        try
        {
            if ((sb.Ast.ProcessBlock ?? sb.Ast.EndBlock) is { } block)
            {
                await this.RunStatementsAsync(block.Statements, output).ConfigureAwait(false);
            }
        }
        catch (ReturnFlow)
        {
        }
        finally
        {
            if (had)
            {
                this._scope.Variables["_"] = saved;
            }
            else
            {
                this._scope.Variables.Remove("_");
            }
        }

        return output;
    }

    private static async Task WhereObjectAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var filter = b.Get("FilterScript") as ScriptBlockValue ?? b.Get("Property") as ScriptBlockValue;
        string? op = CompareSwitches().Select(p => p.Name).FirstOrDefault(b.Flag);
        foreach (var item in input ?? [])
        {
            bool keep;
            if (filter != null)
            {
                keep = ToBool(Unwrap(await e.RunWithItemAsync(filter, item).ConfigureAwait(false)));
            }
            else
            {
                e.CountStep();
                var value = e.GetMember(item, e.ToStr(b.Get("Property")));
                keep = op == null ? ToBool(value)
                    : op.Equals("Contains", StringComparison.OrdinalIgnoreCase) ? e.Enumerate(value).Any(x => e.PsEquals(x, b.Get("Value")))
                    : op.Equals("In", StringComparison.OrdinalIgnoreCase) ? b.List("Value").Any(x => e.PsEquals(x, value))
                    : e.Compare(op.ToLowerInvariant(), value, b.Get("Value"));
            }

            if (keep)
            {
                e.Emit(output, item);
            }
        }
    }

    private static async Task ForEachObjectAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        if (b.Get("Begin") is ScriptBlockValue begin)
        {
            output.AddRange(await e.RunWithItemAsync(begin, null).ConfigureAwait(false));
        }

        var process = b.Get("Process");
        string? member = b.Get("MemberName") is { } m ? e.ToStr(m) : process is ScriptBlockValue ? null : e.ToStr(process);
        foreach (var item in input ?? [])
        {
            if (member != null)
            {
                e.CountStep();
                foreach (var x in e.Enumerate(e.GetMember(item, member)))
                {
                    e.Emit(output, x);
                }

                continue;
            }

            if (process is ScriptBlockValue sb)
            {
                foreach (var x in await e.RunWithItemAsync(sb, item).ConfigureAwait(false))
                {
                    e.Emit(output, x);
                }
            }
        }

        if (b.Get("End") is ScriptBlockValue end)
        {
            output.AddRange(await e.RunWithItemAsync(end, null).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Makes an object of the chosen properties: names (with wildcards) and calculated ones, <c>@{Name=...; Expression=...}</c>.
    /// </summary>
    private async Task<PsObject> SelectPropertiesAsync(object? item, List<object?> properties)
    {
        var o = new PsObject(false);
        foreach (var p in properties)
        {
            if (p is PsObject { IsHashtable: true } calc)
            {
                string name = this.ToStr(calc.Get("Name") ?? calc.Get("n") ?? calc.Get("Label") ?? calc.Get("l"));
                var expr = calc.Get("Expression") ?? calc.Get("e");
                o.Set(name, expr is ScriptBlockValue sb ? Unwrap(await this.RunWithItemAsync(sb, item).ConfigureAwait(false)) : this.GetMember(item, this.ToStr(expr)));
                continue;
            }

            string pattern = this.ToStr(p);
            if (HasWildcard(pattern) && item is PsObject source)
            {
                var re = this.Wildcard(pattern, caseSensitive: false);
                foreach (var n in source.Names.Where(n => re.IsMatch(n)))
                {
                    o.Set(n, source.Get(n));
                }

                continue;
            }

            o.Set(pattern, this.GetMember(item, pattern));
        }

        this.Charge(64L * (o.Count + 1));
        return o;
    }

    private static async Task SelectObjectAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        IEnumerable<object?> items = input ?? [];
        if (b.Flag("Unique"))
        {
            // Items are the same when their text is: a set keeps this linear.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            items = items.Where(x =>
            {
                e.WalkStep();
                return seen.Add(e.Str(e.ToStr(x)));
            }).ToList();
        }

        if (b.Has("Skip"))
        {
            items = items.Skip((int)ToLong(b.Get("Skip")));
        }

        if (b.Has("First"))
        {
            items = items.Take((int)ToLong(b.Get("First")));
        }

        if (b.Has("Last"))
        {
            var all = items.ToList();
            e.Charge(8L * all.Count);
            items = all.Skip(Math.Max(0, all.Count - (int)ToLong(b.Get("Last"))));
        }

        foreach (var item in items)
        {
            e.CountStep();
            if (b.Get("ExpandProperty") is { } expand)
            {
                foreach (var x in e.Enumerate(e.GetMember(item, e.ToStr(expand))))
                {
                    e.Emit(output, x);
                }
            }
            else if (b.Has("Property"))
            {
                e.Emit(output, await e.SelectPropertiesAsync(item, b.List("Property").ToList()).ConfigureAwait(false));
            }
            else
            {
                e.Emit(output, item);
            }
        }
    }

    private async Task<object?> KeyAsync(object? item, object? property) => property switch
    {
        null => item,
        ScriptBlockValue sb => Unwrap(await this.RunWithItemAsync(sb, item).ConfigureAwait(false)),
        _ => this.GetMember(item, this.ToStr(property)),
    };

    private static async Task SortObjectAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var properties = b.Has("Property") ? b.List("Property").ToList() : [null];
        var keyed = new List<(object? Item, object?[] Keys)>();
        foreach (var item in input ?? [])
        {
            e.WalkStep();
            var keys = new object?[properties.Count];
            for (int i = 0; i < keys.Length; i++)
            {
                keys[i] = await e.KeyAsync(item, properties[i]).ConfigureAwait(false);
            }

            keyed.Add((item, keys));
        }

        e.Charge(24L * keyed.Count);
        int Cmp((object? Item, object?[] Keys) x, (object? Item, object?[] Keys) y)
        {
            for (int i = 0; i < x.Keys.Length; i++)
            {
                int c = e.Order(x.Keys[i], y.Keys[i]);
                if (c != 0)
                {
                    return b.Flag("Descending") ? -c : c;
                }
            }

            return 0;
        }

        // A stable sort: List.Sort isn't, so the position breaks ties.
        var sorted = keyed.Select((k, i) => (k, i)).ToList();
        try
        {
            sorted.Sort((x, y) =>
            {
                e._ct.ThrowIfCancellationRequested(); // A long sort still stops at the call's time limit.
                return Cmp(x.k, y.k) is var c and not 0 ? c : x.i.CompareTo(y.i);
            });
        }
        catch (InvalidOperationException ex) when (ex.InnerException is OperationCanceledException or LimitExceeded or PsError)
        {
            throw ex.InnerException;
        }

        (object? Item, object?[] Keys)? last = null;
        foreach (var (k, _) in sorted)
        {
            if (b.Flag("Unique") && last is { } l && Cmp(l, k) == 0)
            {
                continue;
            }

            last = k;
            e.Emit(output, k.Item);
        }
    }

    private static Task MeasureObjectAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var values = (input ?? []).Select(x =>
        {
            e.WalkStep();
            return b.Get("Property") is { } p ? e.GetMember(x, e.ToStr(p)) : x;
        }).Where(v => v != null).ToList();
        var o = new PsObject(false);
        o.Set("Count", values.Count);
        var numbers = b.Flag("Sum") || b.Flag("Average") || b.Flag("Maximum") || b.Flag("Minimum") ? values.Select(ToDouble).ToList() : [];
        o.Set("Average", b.Flag("Average") && numbers.Count > 0 ? numbers.Average() : null);
        o.Set("Sum", b.Flag("Sum") ? numbers.Sum() : null);
        o.Set("Maximum", b.Flag("Maximum") && numbers.Count > 0 ? numbers.Max() : null);
        o.Set("Minimum", b.Flag("Minimum") && numbers.Count > 0 ? numbers.Min() : null);
        o.Set("StandardDeviation", null);
        o.Set("Property", b.Get("Property") is { } prop ? e.ToStr(prop) : null);
        e.Emit(output, o);
        return Task.CompletedTask;
    }

    private static async Task GroupObjectAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        // Keys group by their text without case, as -eq compares them; the index keeps this linear.
        var groups = new List<(object? Key, List<object?> Items)>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in input ?? [])
        {
            e.WalkStep();
            var key = await e.KeyAsync(item, b.Get("Property")).ConfigureAwait(false);
            string text = e.Str(e.ToStr(key));
            if (index.TryGetValue(text, out int g))
            {
                groups[g].Items.Add(item);
            }
            else
            {
                index[text] = groups.Count;
                groups.Add((key, [item]));
            }
        }

        foreach (var (key, items) in groups)
        {
            var o = new PsObject(false);
            o.Set("Count", items.Count);
            o.Set("Name", e.ToStr(key));
            o.Set("Group", items.ToArray());
            e.Charge(8L * items.Count + 128);
            e.Emit(output, o);
        }
    }

    private static async Task SelectStringAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        string pattern = e.ToStr(b.Get("Pattern"));
        var re = e.Pattern(b.Flag("SimpleMatch") ? System.Text.RegularExpressions.Regex.Escape(pattern) : pattern, b.Flag("CaseSensitive"));
        var sources = new List<(string? Path, List<string> Lines)>();
        if (b.Has("Path"))
        {
            foreach (var p in e.Resolve(b, b.List("Path")))
            {
                string text = "";
                if (await e.TryAsync(b, () => text = e._shell.Fs.ReadAllText(p)).ConfigureAwait(false))
                {
                    sources.Add((p, Lines(e.Str(text)))); // The text, and below the lines copied from it.
                    e.Charge(2L * text.Length);
                }
            }
        }
        else
        {
            foreach (var item in b.Has("InputObject") ? b.List("InputObject") : input ?? [])
            {
                if (item is PsObject { Kind: "File" } file)
                {
                    string p = e.ToStr(file.Get("FullName")), text = "";
                    if (await e.TryAsync(b, () => text = e._shell.Fs.ReadAllText(p)).ConfigureAwait(false))
                    {
                        sources.Add((p, Lines(e.Str(text)))); // The text, and below the lines copied from it.
                        e.Charge(2L * text.Length);
                    }
                }
                else
                {
                    sources.Add((null, [e.Str(e.ToStr(item))]));
                }
            }
        }

        foreach (var (path, lines) in sources)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                e.CountStep();
                if (re.IsMatch(lines[i]) == b.Flag("NotMatch"))
                {
                    continue;
                }

                string shown = path == null ? lines[i] : $"{e.Relative(path)}:{i + 1}:{lines[i]}";
                var o = new PsObject(false) { Kind = "Match", Text = shown };
                o.Set("Line", lines[i]);
                o.Set("LineNumber", i + 1);
                o.Set("Path", path ?? "InputStream");
                o.Set("Filename", path == null ? "InputStream" : VirtualFileSystem.GetName(path));
                o.Set("Pattern", pattern);
                e.Charge(128);
                e.Emit(output, o);
            }
        }
    }

    private string Relative(string path) =>
        path.StartsWith(this._location.TrimEnd('/') + "/", StringComparison.Ordinal) ? path[(this._location.TrimEnd('/').Length + 1)..] : path;

    // ---------- JSON ----------

    private static Task ConvertToJsonAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        var items = b.Has("InputObject") ? [b.Get("InputObject")] : input ?? [];
        object? value = items.Count == 1 && !b.Flag("AsArray") ? items[0] : items.SelectMany(i => b.Has("InputObject") ? e.Enumerate(i) : [i]).ToArray();
        int depth = b.Has("Depth") ? (int)Math.Clamp(ToLong(b.Get("Depth")), 0, 100) : 2;
        var sb = new System.Text.StringBuilder();
        bool truncated = false;
        e.Json(sb, value, 0, depth, b.Flag("Compress"), ref truncated);
        if (truncated)
        {
            e._ctx.Stdout.Write($"WARNING: Resulting JSON is truncated as serialization has exceeded the set depth of {depth}.\n");
        }

        e.Emit(output, e.Str(sb.ToString()));
        return Task.CompletedTask;
    }

    private void Json(System.Text.StringBuilder sb, object? v, int level, int depth, bool compress, ref bool truncated)
    {
        this.CheckLength(sb.Length);
        this.WalkStep();
        if (level > MaxValueDepth)
        {
            throw TooDeep();
        }

        string pad = compress ? "" : new string(' ', 2 * (level + 1)), end = compress ? "" : new string(' ', 2 * level), nl = compress ? "" : "\n";
        switch (v)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case DateTime t:
                sb.Append('"').Append(t.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)).Append('"');
                break;
            case string or char:
                JsonString(sb, this.ToStr(v));
                break;
            case IList<object?> list:
                if (list.Count == 0)
                {
                    sb.Append("[]");
                    break;
                }

                if (level >= depth)
                {
                    truncated = true;
                    JsonString(sb, this.ToStr(list));
                    break;
                }

                sb.Append('[').Append(nl);
                for (int i = 0; i < list.Count; i++)
                {
                    sb.Append(pad);
                    this.Json(sb, list[i], level + 1, depth, compress, ref truncated);
                    sb.Append(i + 1 < list.Count ? "," : "").Append(nl);
                }

                sb.Append(end).Append(']');
                break;
            case PsObject o:
                if (level >= depth && o.Count > 0)
                {
                    truncated = true;
                    JsonString(sb, this.ToStr(o));
                    break;
                }

                if (o.Count == 0)
                {
                    sb.Append("{}");
                    break;
                }

                sb.Append('{').Append(nl);
                int n = 0;
                foreach (var (k, val) in o.Pairs)
                {
                    sb.Append(pad);
                    JsonString(sb, k);
                    sb.Append(compress ? ":" : ": ");
                    this.Json(sb, val, level + 1, depth, compress, ref truncated);
                    sb.Append(++n < o.Count ? "," : "").Append(nl);
                }

                sb.Append(end).Append('}');
                break;
            case ScriptBlockValue s:
                JsonString(sb, s.ToString());
                break;
            default:
                sb.Append(this.ToStr(v));
                break;
        }
    }

    private static void JsonString(System.Text.StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                < ' ' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }

        sb.Append('"');
    }

    private static Task ConvertFromJsonAsync(Evaluator e, Bound b, List<object?>? input, List<object?> output)
    {
        string text = b.Has("InputObject") ? e.ToStr(b.Get("InputObject")) : string.Join("\n", (input ?? []).Select(e.ToStr));
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            throw new PsError(b.Name, $"Conversion from JSON failed with error: {ex.Message}");
        }

        using (doc)
        {
            var value = e.FromJson(doc.RootElement, b.Flag("AsHashtable"));
            foreach (var item in doc.RootElement.ValueKind == JsonValueKind.Array ? e.Enumerate(value) : [value])
            {
                e.Emit(output, item);
            }
        }

        return Task.CompletedTask;
    }

    private object? FromJson(JsonElement el, bool hashtable)
    {
        this.Charge(32);
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var o = new PsObject(hashtable);
                foreach (var p in el.EnumerateObject())
                {
                    o.Set(p.Name, this.FromJson(p.Value, hashtable));
                }

                return o;
            }

            case JsonValueKind.Array:
                return el.EnumerateArray().Select(x => this.FromJson(x, hashtable)).ToArray();
            case JsonValueKind.String:
                return this.Str(el.GetString() ?? "");
            case JsonValueKind.Number:
                return el.TryGetInt32(out int i) ? i : el.TryGetInt64(out long l) ? l : el.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }
}

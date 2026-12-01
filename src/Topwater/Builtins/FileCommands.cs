// Copyright (c) Grant Miller. Licensed under the MIT License.

// The file commands: ls, cat, mkdir, touch, rm, rmdir, cp, mv, ln, find, tree, stat, du, df, chmod, chown, chgrp, less, more
// and file. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Topwater;

internal static partial class Builtins
{
    /// <summary>
    /// Turns a file system error of the form "/abs/dir/x: reason" into ("arg/x", reason), so the path reads the way the user
    /// typed it.
    /// </summary>
    private static (string Path, string Reason) Typed(ShellException e, string arg, string abs)
    {
        int i = e.Message.LastIndexOf(": ", StringComparison.Ordinal);
        var path = i < 0 ? abs : e.Message[..i];
        return (path == abs ? arg : path.StartsWith(abs.TrimEnd('/') + "/") ? arg.TrimEnd('/') + path[abs.TrimEnd('/').Length..] : path, e.Message[(i + 2)..]);
    }

    /// <summary>
    /// Parses the time for <c>touch -t [[CC]YY]MMDDhhmm[.ss]</c>. A two-digit year from 69 to 99 means 19YY; any other means 20YY.
    /// </summary>
    private static DateTime? TouchStamp(string t, DateTime now)
    {
        var m = System.Text.RegularExpressions.Regex.Match(t, @"^(\d{2}|\d{4})?(\d{2})(\d{2})(\d{2})(\d{2})(?:\.(\d{2}))?$");
        if (!m.Success)
        {
            return null;
        }

        var y = m.Groups[1].Value;
        int year = y.Length == 0 ? now.Year : y.Length == 4 ? int.Parse(y) : int.Parse(y) + (int.Parse(y) >= 69 ? 1900 : 2000);
        try
        {
            return new DateTime(year, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value),
                m.Groups[6].Success ? int.Parse(m.Groups[6].Value) : 0, DateTimeKind.Utc);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>
    /// Formats a size for <c>ls -h</c>: in powers of 1024, rounded up, with one decimal below 10 (4.0K, 1.1M) and whole numbers
    /// above (121K).
    /// </summary>
    private static string HumanSize(long n)
    {
        if (n < 1024)
        {
            return n.ToString(CultureInfo.InvariantCulture);
        }

        double v = n;
        int u = -1;
        do { v /= 1024; u++; } while (v >= 1024 && u < 5);
        if (Math.Ceiling(v * 10) / 10 is var tenths and < 10)
        {
            return tenths.ToString("0.0", CultureInfo.InvariantCulture) + "KMGTPE"[u];
        }

        v = Math.Ceiling(v);
        return v >= 1024 && u < 5 ? "1.0" + "KMGTPE"[u + 1] : v.ToString("0", CultureInfo.InvariantCulture) + "KMGTPE"[u];
    }

    /// <summary>
    /// Formats the date that <c>ls -l</c> shows: "Nov 25 16:52" within the last six months, otherwise "Jan  2  2020" (future
    /// times included). With a <c>--time-style</c> it uses that style instead: full-iso, long-iso, iso, or +FORMAT (where FORMAT is
    /// for old times and NEWLINE FORMAT for recent ones).
    /// </summary>
    private static string LsDate(DateTime t, DateTime now, string? style = null)
    {
        bool recent = t <= now && (now - t).TotalSeconds < 15778476;
        return style switch
        {
            "full-iso" => Strftime(t, "%Y-%m-%d %H:%M:%S.%N %z"),
            "long-iso" => Strftime(t, "%Y-%m-%d %H:%M"),
            "iso" => Strftime(t, recent ? "%m-%d %H:%M" : "%Y-%m-%d "),
            ['+', ..] => style[1..].Split('\n', 2) is var f && recent && f.Length > 1 ? Strftime(t, f[1]) : Strftime(t, f[0]),
            _ => string.Format(CultureInfo.InvariantCulture, recent ? "{0:MMM} {1,2} {0:HH:mm}" : "{0:MMM} {1,2}  {0:yyyy}", t, t.Day),
        };
    }

    private static readonly string[] s_timeStyles = ["full-iso", "long-iso", "iso", "locale", "posix-full-iso", "posix-long-iso", "posix-iso", "posix-locale"];

    /// <summary>
    /// Resolves the argument of <c>ls --time-style</c>: a style name, a unique abbreviation of one, or +FORMAT. The posix- styles
    /// act as the plain ones, since the locale is not POSIX.
    /// </summary>
    private static string TimeStyle(string arg)
    {
        if (arg.StartsWith('+'))
        {
            return arg;
        }

        var hits = s_timeStyles.Contains(arg) ? [arg] : s_timeStyles.Where(s => s.StartsWith(arg, StringComparison.Ordinal)).ToArray();
        if (hits.Length != 1)
        {
            throw new ShellException(CommandSpec.Message("ls", "badTimeStyle", ("problem", hits.Length == 0 ? "invalid" : "ambiguous"), ("value", arg)), 2);
        }

        return hits[0].StartsWith("posix-", StringComparison.Ordinal) ? hits[0][6..] : hits[0];
    }

    /// <summary>
    /// Formats the space a file takes for <c>ls -s</c>, in KiB (or in <c>-h</c> units).
    /// </summary>
    private static string BlockSize(FileStat st, bool human) => human ? HumanSize(st.Blocks * 512) : (st.Blocks / 2).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Builds the rows of <c>ls -l</c>, each column as wide as its widest entry (owners aligned left, numbers aligned right).
    /// </summary>
    /// <param name="widthFrom">
    /// More entries that count toward the widths. ls sizes the columns for its file operands over all operands, directories
    /// included.
    /// </param>
    private static IEnumerable<string> LongEntries(CommandContext ctx, IEnumerable<(string Abs, string Name)> entries, bool human, IEnumerable<string>? widthFrom = null,
        string? style = null, bool blocks = false, bool follow = false, Func<FileStat, string>? classify = null)
    {
        var now = ctx.Fs.Clock();
        string Size(FileStat st) => human ? HumanSize(st.Size) : st.Size.ToString(CultureInfo.InvariantCulture);
        // An entry is broken when -L meets a link that leads nowhere; it shows as a row of question marks.
        var rows = entries.Select(e => (Broken: follow && !ctx.Fs.Exists(e.Abs), e.Name, e.Abs))
            .Select(e => (St: ctx.Fs.Stat(e.Abs, follow && !e.Broken), e.Broken, e.Name, e.Abs)).Select(r => (r.St, r.Broken, r.Name, r.Abs,
            Links: r.St.Links.ToString(CultureInfo.InvariantCulture), Size: Size(r.St))).ToList();
        if (rows.Count == 0)
        {
            yield break;
        }

        var all = rows.Where(r => !r.Broken).Select(r => r.St).Concat((widthFrom ?? []).Select(p => ctx.Fs.Stat(p, follow))).ToList();
        int Width(Func<FileStat, string> f) => all.Select(s => f(s).Length).DefaultIfEmpty(1).Max();
        int lw = Width(s => s.Links.ToString(CultureInfo.InvariantCulture)), ow = Width(s => s.Owner), sw = Width(Size), bw = Width(s => BlockSize(s, human));
        int dw = Width(s => LsDate(s.Modified, now, style));
        foreach (var r in rows)
        {
            if (r.Broken)
            {
                yield return (blocks ? "?".PadLeft(bw) + " " : "") + $"l????????? {"?".PadLeft(lw)} {"?".PadRight(ow)} {"?".PadRight(ow)} {"?".PadLeft(sw)} {"?".PadLeft(dw)} {r.Name}";
                continue;
            }
            // A link shows where it points, and -F marks the type of that target.
            var name = r.St.LinkTarget is { } t ? r.Name + " -> " + t + (classify != null && ctx.Fs.Exists(r.Abs) ? classify(ctx.Fs.Stat(r.Abs)) : "")
                : r.Name + (classify?.Invoke(r.St) ?? "");
            yield return (blocks ? BlockSize(r.St, human).PadLeft(bw) + " " : "")
                + $"{VirtualFileSystem.FormatMode(r.St)} {r.Links.PadLeft(lw)} {r.St.Owner.PadRight(ow)} {r.St.Owner.PadRight(ow)} {r.Size.PadLeft(sw)} {LsDate(r.St.Modified, now, style)} {name}";
        }
    }

    private static string ShowNonprinting(string line) => string.Concat(line.Select(c =>
        c == '\t' || (c >= 32 && c < 127) || c > 159 ? c.ToString() : c == 127 ? "^?" : c < 32 ? "^" + (char)(c + 64) : "M-^" + (char)(c - 64)));

    private static bool LooksJson(string t)
    {
        var s = t.TrimStart();
        if (s.Length == 0 || s[0] is not ('{' or '['))
        {
            return false;
        }

        try { JsonDocument.Parse(t); return true; } catch (JsonException) { return false; }
    }

    private static void RegisterFileCommands(Shell shell)
    {
        shell.Register("ls", ctx =>
        {
            // The option \u0001 stands for --time-style=STYLE and \u0002 for --full-time.
            var a = Args.Parse(ctx.Args, CommandSpec.Of("ls"));
            var paths = a.Positional.Count > 0 ? a.Positional : ["."];
            bool lng = a.Has('l') || a.Has('\u0002'), human = a.Has('h'), blocks = a.Has('s'), deref = a.Has('L');
            var style = a.Has('\u0002') ? "full-iso" : lng && a.Value('\u0001') is { } ts ? TimeStyle(ts) : null;
            var fs = ctx.Fs;
            int code = 0;
            // The mark -F gives each kind of entry. A link itself gets @, unless -L follows it.
            string Classify(FileStat st) => st.IsDirectory ? "/" : st.IsSymlink ? "@" : (st.Mode & 0x49) != 0 ? "*" : "";
            void Show(IEnumerable<(string Abs, string Name)> entries, bool follow, IEnumerable<string>? widthFrom = null)
            {
                var named = entries.Select(e => (e.Abs, Name: e.Name + (!lng && a.Has('F') && fs.Exists(e.Abs, follow) ? Classify(fs.Stat(e.Abs, follow)) : ""))).ToList();
                if (lng) { WriteLines(ctx.Stdout, LongEntries(ctx, named, human, widthFrom, style, blocks, follow, a.Has('F') ? Classify : null)); return; }
                if (!blocks) { WriteLines(ctx.Stdout, named.Select(e => e.Name)); return; }
                var sizes = named.Select(e => follow && !fs.Exists(e.Abs) ? "?" : BlockSize(fs.Stat(e.Abs, follow), human)).ToList();
                int w = sizes.Select(x => x.Length).DefaultIfEmpty(0).Max();
                WriteLines(ctx.Stdout, named.Select((e, k) => sizes[k].PadLeft(w) + " " + e.Name));
            }

            // A link named on the command line is followed to a directory, unless -l, -d or -F shows the link itself.
            bool FollowOperand(string p) => deref || a.Has('H') || p.EndsWith('/') || !(lng || a.Has('d') || a.Has('F'));
            bool Exists(string p) => fs.Exists(ctx.ResolvePath(p), deref || p.EndsWith('/'));
            FileStat StatOf(string p) => fs.Stat(ctx.ResolvePath(p), deref || a.Has('H') || p.EndsWith('/'));

            // Operands are listed like directory entries: in byte order (the C locale) or by -t or -S, and reversed by -r.
            List<string> Ordered(IEnumerable<string> ps)
            {
                var list = ps.OrderBy(p => p, StringComparer.Ordinal).ToList();
                if (a.Has('t'))
                {
                    list = list.OrderByDescending(p => StatOf(p).Modified).ToList();
                }

                if (a.Has('S'))
                {
                    list = list.OrderByDescending(p => StatOf(p).Size).ToList();
                }

                if (a.Has('r'))
                {
                    list.Reverse();
                }

                return list;
            }
            var files = Ordered(paths.Where(p => Exists(p) && (a.Has('d') || !fs.IsDirectory(ctx.ResolvePath(p), FollowOperand(p)))));
            foreach (var p in paths.Where(p => !Exists(p))) { ctx.Stderr.WriteLine("ls: " + CommandSpec.Message("ls", "cannotAccess", ("file", p), ("errno", fs.WhyMissing(ctx.ResolvePath(p), deref || p.EndsWith('/'))))); code = 2; }
            foreach (var group in files.GroupBy(p => deref || a.Has('H') || p.EndsWith('/')))
            {
                Show(group.Select(f => (ctx.ResolvePath(f), f)), group.Key, paths.Except(files).Where(Exists).Select(ctx.ResolvePath));
            }

            var dirs = Ordered(paths.Except(files).Where(p => fs.IsDirectory(ctx.ResolvePath(p))));
            bool first = files.Count == 0;
            var listed = new HashSet<string>(StringComparer.Ordinal); // Real paths, so -RL stops at a link back up the tree.
            void ListDir(string abs, string label)
            {
                abs = fs.RealPath(abs, out _) ?? abs; // Where it really is, so "." and ".." are the directories themselves.
                if (a.Has('R') && deref && !listed.Add(abs))
                {
                    ctx.Stderr.WriteLine("ls: " + CommandSpec.Message("ls", "alreadyListed", ("file", label)));
                    code = 2;
                    return;
                }
                if (paths.Count > 1 || a.Has('R'))
                {
                    ctx.Stdout.WriteLine((first ? "" : "\n") + label + ":");
                }

                first = false;
                if (!fs.CanRead(abs)) { ctx.Stderr.WriteLine("ls: " + CommandSpec.Message("ls", "cannotOpenDirectory", ("file", label), ("errno", "Permission denied"))); code = 2; return; }
                var entries = fs.List(abs).Where(n => a.Has('a') || a.Has('A') || !n.StartsWith('.')).ToList();
                if (deref && (lng || blocks)) // A link that leads nowhere gets an error, then a row of question marks.
                {
                    foreach (var n in entries.Where(n => !fs.Exists(VirtualFileSystem.Normalize(abs, n))))
                    {
                        ctx.Stderr.WriteLine("ls: " + CommandSpec.Message("ls", "cannotAccess", ("file", (label == "." ? "" : label.TrimEnd('/') + "/") + n), ("errno", fs.WhyMissing(VirtualFileSystem.Normalize(abs, n)))));
                        code = 1;
                    }
                }

                FileStat St(string n) => fs.Stat(VirtualFileSystem.Normalize(abs, n), deref && fs.Exists(VirtualFileSystem.Normalize(abs, n)));
                if (a.Has('t'))
                {
                    entries = entries.OrderByDescending(n => St(n).Modified).ToList();
                }

                if (a.Has('S'))
                {
                    entries = entries.OrderByDescending(n => St(n).Size).ToList();
                }

                if (a.Has('a'))
                {
                    entries.InsertRange(0, [".", ".."]);
                }

                if (a.Has('r'))
                {
                    entries.Reverse();
                }

                if (lng || blocks)
                {
                    long kib = entries.Sum(n => St(n).Blocks / 2);
                    ctx.Stdout.WriteLine($"total {(human ? HumanSize(kib * 1024) : kib)}");
                }
                Show(entries.Select(n => (VirtualFileSystem.Normalize(abs, n), n)), deref);
                if (!a.Has('R'))
                {
                    return;
                }

                foreach (var n in entries.Where(n => n is not "." and not ".."))
                {
                    var child = VirtualFileSystem.Normalize(abs, n);
                    if (fs.IsDirectory(child, deref))
                    {
                        ListDir(child, label.TrimEnd('/') + "/" + n);
                    }
                }
            }
            foreach (var d in dirs)
            {
                ListDir(ctx.ResolvePath(d), d);
            }

            return code;
        });

        shell.Register("cat", async ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("cat"));
            bool ends = a.Has('A') || a.Has('E') || a.Has('e'), tabs = a.Has('A') || a.Has('T'), nonprint = a.Has('A') || a.Has('v') || a.Has('e');
            bool plain = !(a.Has('n') || a.Has('b') || a.Has('s') || ends || tabs || nonprint);
            int code = 0, lineNo = 0, written = 0;
            bool prevBlank = false;
            // Copied a piece at a time, letting a pipe drain in between, so cat holds at most a pipe's worth of a big input.
            if (plain)
            {
                foreach (var f in a.Positional.Count == 0 ? ["-"] : a.Positional)
                {
                    if (f == "-")
                    {
                        while (ctx.StdinBuffer.ReadSome() is { } piece)
                        {
                            ctx.Stdout.Write(piece);
                            await Shell.YieldAsync(ctx.Stdout).ConfigureAwait(false);
                        }

                        continue;
                    }

                    foreach (var (_, text) in Inputs(ctx, [f], () => code = 1, streams: true))
                    {
                        for (int at = 0; at < text.Length; at += Shell.Pipe.Capacity)
                        {
                            ctx.Stdout.Write(text.AsSpan(at, Math.Min(Shell.Pipe.Capacity, text.Length - at)));
                            await Shell.YieldAsync(ctx.Stdout).ConfigureAwait(false);
                        }
                    }
                }

                return code;
            }

            foreach (var raw in InputLines(ctx, a.Positional, () => code = 1))
            {
                bool terminated = raw.EndsWith('\n');
                var line = terminated ? raw[..^1] : raw;
                if (a.Has('s') && line.Length == 0 && prevBlank)
                {
                    continue;
                }

                prevBlank = line.Length == 0;
                if (nonprint)
                {
                    line = ShowNonprinting(line);
                }

                if (tabs)
                {
                    line = line.Replace("\t", "^I");
                }

                if (!(a.Has('b') && line.Length == 0) && (a.Has('n') || a.Has('b')))
                {
                    ctx.Stdout.Write($"{++lineNo,6}\t");
                }

                ctx.Stdout.Write(terminated ? line + (ends ? "$\n" : "\n") : line); // An unterminated last line gets neither a newline nor a $.
                if (++written % 256 == 0)
                {
                    await Shell.YieldAsync(ctx.Stdout).ConfigureAwait(false);
                }
            }

            return code;
        });

        shell.Register("mkdir", ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("mkdir"));
            if (a.Positional.Count == 0)
            {
                throw new UsageException(CommandSpec.Message("mkdir", "missingOperand"));
            }

            int code = 0;
            foreach (var p in a.Positional)
            {
                try { ctx.Fs.CreateDirectory(ctx.ResolvePath(p), a.Has('p')); }
                catch (ShellException e) { ctx.Stderr.WriteLine("mkdir: " + CommandSpec.Message("mkdir", "cannotCreateDirectory", ("file", p), ("reason", e.Message[(e.Message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..]))); code = 1; }
            }
            return code;
        });

        shell.Register("touch", ctx =>
        {
            // shortcut: A file has one modification time, and -a and -m both set it.
            var a = Args.Parse(ctx.Args, CommandSpec.Of("touch"));
            if (a.Positional.Count == 0)
            {
                throw new UsageException(CommandSpec.Message("touch", "missingFileOperand"));
            }

            DateTime? when = null;
            if (a.Value('r') is { } reference)
            {
                var abs = ctx.ResolvePath(reference);
                if (!ctx.Fs.Exists(abs))
                {
                    throw new ShellException(CommandSpec.Message("touch", "failedToGetAttributes", ("file", reference), ("reason", ctx.Fs.WhyMissing(abs))));
                }

                when = ctx.Fs.Stat(abs).Modified;
            }
            if (a.Value('d') is { } d)
            {
                try { when = ParseDate(d, when ?? ctx.Fs.Clock()); }
                catch (ShellException) { throw new ShellException(CommandSpec.Message("touch", "invalidDateFormat", ("value", d))); }
            }

            if (a.Value('t') is { } t)
            {
                when = TouchStamp(t, ctx.Fs.Clock()) ?? throw new ShellException(CommandSpec.Message("touch", "invalidDateFormat", ("value", t)));
            }

            int code = 0;
            foreach (var p in a.Positional)
            {
                var path = ctx.ResolvePath(p);
                if (a.Has('c') && !ctx.Fs.Exists(path))
                {
                    continue;
                }
                // The owner may set any time. Others need write access, which only lets them set the current time.
                try
                {
                    if (a.Has('h') && ctx.Fs.IsSymlink(path))
                    {
                        ctx.Fs.SetModifiedTime(path, when ?? ctx.Fs.Clock(), follow: false);
                    }
                    else if (!ctx.Fs.Exists(path))
                    {
                        ctx.Fs.Touch(path); if (when is { } w)
                        {
                            ctx.Fs.SetModifiedTime(path, w);
                        }
                    }
                    else
                    {
                        try { ctx.Fs.SetModifiedTime(path, when ?? ctx.Fs.Clock()); }
                        catch (ShellException) when (when == null || !ctx.Fs.CanWrite(path)) { ctx.Fs.Touch(path); }
                    }
                }
                catch (ShellException e) { ctx.Stderr.WriteLine("touch: " + CommandSpec.Message("touch", "cannotTouch", ("file", p), ("reason", Typed(e, p, path).Reason))); code = 1; }
            }
            return code;
        });

        shell.Register("rm", ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("rm"));
            bool recursive = a.Has('r') || a.Has('R');
            if (a.Positional.Count == 0 && !a.Has('f'))
            {
                throw new UsageException(CommandSpec.Message("rm", "missingOperand"));
            }

            int code = 0;
            foreach (var p in a.Positional)
            {
                var abs = ctx.ResolvePath(p);
                if (!ctx.Fs.Exists(abs, follow: false))
                {
                    if (!a.Has('f') || ctx.Fs.WhyMissing(abs, follow: false) != "No such file or directory") { ctx.Stderr.WriteLine("rm: " + CommandSpec.Message("rm", "cannotRemove", ("file", p), ("reason", ctx.Fs.WhyMissing(abs, follow: false)))); code = 1; }
                    continue;
                }
                if (ctx.Fs.IsDirectory(abs, follow: p.EndsWith('/')) && !recursive && !a.Has('d')) { ctx.Stderr.WriteLine("rm: " + CommandSpec.Message("rm", "cannotRemove", ("file", p), ("reason", "Is a directory"))); code = 1; continue; }
                if (p.EndsWith('/') && ctx.Fs.IsSymlink(abs) && !ctx.Fs.IsDirectory(abs)) // "link/" names what the link leads to, which is not a directory.
                {
                    if (!a.Has('f')) { ctx.Stderr.WriteLine("rm: " + CommandSpec.Message("rm", "cannotRemove", ("file", p), ("reason", "Not a directory"))); code = 1; }
                    continue;
                }
                if (recursive && p.EndsWith('/') && ctx.Fs.IsSymlink(abs) && ctx.Fs.IsDirectory(abs))
                {
                    // As in GNU rm, "link/" is the directory the link leads to, which is emptied; the link itself is not a directory to remove.
                    foreach (var n in ctx.Fs.List(abs))
                    {
                        try { ctx.Fs.Delete(abs + "/" + n, recursive: true); }
                        catch (ShellException e) { var (path, why) = Typed(e, p.TrimEnd('/') + "/" + n, abs + "/" + n); ctx.Stderr.WriteLine("rm: " + CommandSpec.Message("rm", "cannotRemove", ("file", path), ("reason", why))); }
                    }

                    if (!a.Has('f')) { ctx.Stderr.WriteLine("rm: " + CommandSpec.Message("rm", "cannotRemove", ("file", p), ("reason", "Not a directory"))); code = 1; }
                    continue;
                }
                try { ctx.Fs.Delete(abs, recursive); }
                catch (ShellException e) { var (path, why) = Typed(e, p, abs); ctx.Stderr.WriteLine("rm: " + CommandSpec.Message("rm", "cannotRemove", ("file", path), ("reason", why))); code = 1; }
            }
            return code;
        });

        shell.Register("rmdir", ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("rmdir"));
            if (a.Positional.Count == 0)
            {
                throw new UsageException(CommandSpec.Message("rmdir", "missingOperand"));
            }

            int code = 0;
            foreach (var arg in a.Positional)
            {
                if (arg.EndsWith('/') && ctx.Fs.IsSymlink(ctx.ResolvePath(arg))) { ctx.Stderr.WriteLine("rmdir: " + CommandSpec.Message("rmdir", "failedToRemove", ("file", arg), ("reason", "Symbolic link not followed"))); code = 1; continue; }
                // With -p, remove a/b/c, then a/b, then a.
                for (var p = arg.TrimEnd('/'); p.Length > 0; p = a.Has('p') && p.LastIndexOf('/') is var i and > 0 ? p[..i].TrimEnd('/') : "")
                {
                    ctx.Budget.Check(ctx.CancellationToken); // Each level resolves the whole path again (2,000 levels took 5 s), so the clock every level.
                    var abs = ctx.ResolvePath(p);
                    string? why = !ctx.Fs.IsDirectory(abs, follow: false) ? (ctx.Fs.Exists(abs, follow: false) ? "Not a directory" : ctx.Fs.WhyMissing(abs)) : null;
                    if (why == null)
                    {
                        try
                        {
                            ctx.Fs.Delete(abs); if (a.Has('v'))
                            {
                                ctx.Stdout.WriteLine($"rmdir: removing directory, {QuoteAlways(p)}");
                            }
                        }
                        catch (ShellException e) { why = Typed(e, p, abs).Reason; }
                    }

                    if (why != null) { ctx.Stderr.WriteLine("rmdir: " + CommandSpec.Message("rmdir", "failedToRemove", ("file", p), ("reason", why))); code = 1; break; }
                }
            }
            return code;
        });

        CommandHandler copyOrMove = ctx =>
        {
            bool move = ctx.Name == "mv";
            // cp --backup[=CONTROL] takes an optional value, so it is read here, before the shared parser runs.
            string? control = null;
            var args = ctx.Args.Where(x =>
            {
                if (move || !(x == "--backup" || x.StartsWith("--backup=", StringComparison.Ordinal)))
                {
                    return true;
                }

                control = x.Length > 9 ? x[9..] : "";
                return false;
            }).ToList();
            var a = Args.Parse(args, CommandSpec.Of(ctx.Name));
            if (a.Has('b'))
            {
                control ??= "";
            }

            if (control == "")
            {
                control = ctx.Shell.Environment.GetValueOrDefault("VERSION_CONTROL", "existing");
            }

            var backup = control switch
            {
                null or "none" or "off" => null,
                "simple" or "never" => "simple",
                "existing" or "nil" => "existing",
                "numbered" or "t" => "numbered",
                _ => throw new UsageException(CommandSpec.Message("cp", "invalidBackupType", ("value", control))),
            };
            var suffix = a.Value('S') ?? ctx.Shell.Environment.GetValueOrDefault("SIMPLE_BACKUP_SUFFIX", "~");
            // cp follows a symbolic link it is given unless it copies recursively (-r, -a) or is told not to; -L follows them all.
            bool followTop = !move && !(a.Has('P') || a.Has('d') || a.Has('a')) && (a.Has('L') || a.Has('H') || !(a.Has('r') || a.Has('R')));
            if (a.Positional.Count < 2)
            {
                throw new UsageException(a.Positional.Count == 0 ? CommandSpec.Message(ctx.Name, "missingFileOperand") : CommandSpec.Message(ctx.Name, "missingDestination", ("file", a.Positional[0])));
            }

            var sources = a.Positional.Take(a.Positional.Count - 1).ToList();
            var destArg = a.Positional[^1];
            var dest = ctx.ResolvePath(destArg);
            bool destIsDir = ctx.Fs.IsDirectory(dest);
            if ((sources.Count > 1 || destArg.EndsWith('/') && !ctx.Fs.IsDirectory(ctx.ResolvePath(sources[0]))) && !destIsDir)
            {
                if (sources.Count == 1 && !ctx.Fs.Exists(ctx.ResolvePath(sources[0])))
                {
                    throw new ShellException(CommandSpec.Message(ctx.Name, "cannotStat", ("file", sources[0]), ("errno", "No such file or directory")));
                }

                if (sources.Count > 1)
                {
                    throw new ShellException(CommandSpec.Message(ctx.Name, "targetFailed", ("file", destArg), ("errno", ctx.Fs.Exists(dest) ? "Not a directory" : "No such file or directory")));
                }

                throw new ShellException(move ? CommandSpec.Message("mv", "cannotMove", ("source", sources[0]), ("dest", destArg), ("errno", "Not a directory")) : CommandSpec.Message("cp", "cannotCreate", ("kind", "regular file"), ("file", destArg), ("errno", "Not a directory")));
            }
            int code = 0;
            foreach (var s in sources)
            {
                var src = ctx.ResolvePath(s);
                if (!ctx.Fs.Exists(src, followTop)) { ctx.Stderr.WriteLine($"{ctx.Name}: " + CommandSpec.Message(ctx.Name, "cannotStat", ("file", s), ("errno", ctx.Fs.WhyMissing(src, followTop)))); code = 1; continue; }
                if (!move && ctx.Fs.IsDirectory(src, followTop) && !(a.Has('r') || a.Has('R') || a.Has('a')))
                { ctx.Stderr.WriteLine("cp: " + CommandSpec.Message("cp", "omittingDirectory", ("file", s))); code = 1; continue; }
                var target = destIsDir ? VirtualFileSystem.Normalize(dest, VirtualFileSystem.GetName(src)) : dest;
                if (target != src && !move && followTop && ctx.Fs.SameFile(src, target)) // The same file through a link or another hard link; the plain case is a clash below.
                { ctx.Stderr.WriteLine("cp: " + CommandSpec.Message("cp", "sameFile", ("source", s), ("dest", destIsDir ? destArg.TrimEnd('/') + "/" + VirtualFileSystem.GetName(src) : destArg))); code = 1; continue; }
                if (!move && ctx.Fs.IsFile(src, followTop) && ctx.Fs.IsSymlink(target) && !ctx.Fs.Exists(target))
                { ctx.Stderr.WriteLine("cp: " + CommandSpec.Message("cp", "danglingSymlink", ("file", destIsDir ? destArg.TrimEnd('/') + "/" + VirtualFileSystem.GetName(src) : destArg))); code = 1; continue; }
                if (target == "/dev/null" && !move)
                {
                    continue; // Copying to /dev/null discards the data.
                }

                var shown = destIsDir ? destArg.TrimEnd('/') + "/" + VirtualFileSystem.GetName(src) : destArg;
                bool srcDir = ctx.Fs.IsDirectory(src, followTop);
                // A move onto another name of the same file, or onto the file a link names, would lose it, so mv refuses as GNU mv does.
                bool sameFile = target == src || move && (ctx.Fs.SameFile(src, target, follow: false) || ctx.Fs.IsSymlink(src) && !ctx.Fs.IsSymlink(target) && ctx.Fs.SameFile(src, target));
                string? clashKey = sameFile ? "sameFile"
                    : srcDir && target.StartsWith(src + "/", StringComparison.Ordinal) ? "intoItself"
                    : !ctx.Fs.Exists(target) ? null
                    : srcDir && !ctx.Fs.IsDirectory(target) ? "overwriteNonDirectory"
                    : !srcDir && ctx.Fs.IsDirectory(target) ? "overwriteDirectory"
                    : move && srcDir && ctx.Fs.List(target).Count > 0 ? "notEmpty"
                    : null;
                string? clash = clashKey == null ? null : CommandSpec.Message(ctx.Name, clashKey, ("source", s), ("dest", shown));
                if (clash != null)
                {
                    ctx.Stderr.WriteLine($"{ctx.Name}: {clash}");
                    code = 1;
                    // cp creates the copy and fills it until it reaches the copy itself.
                    if (!move && clashKey == "intoItself")
                    {
                        CopyIntoItself(ctx, src, target, []);
                    }

                    continue;
                }
                if (backup != null && ctx.Fs.IsFile(target, follow: false))
                {
                    ctx.Fs.Move(target, BackupName(ctx.Fs, target, backup, suffix));
                }

                if (move && srcDir && ctx.Fs.IsDirectory(target))
                {
                    ctx.Fs.Delete(target); // An empty directory is replaced.
                }

                try
                {
                    if (move)
                    {
                        ctx.Fs.Move(src, target);
                    }
                    else
                    {
                        ctx.Fs.Copy(src, target, (abs, dir) =>
                    {
                        var p = Typed(new ShellException(abs + ": "), s, src).Path;
                        ctx.Stderr.WriteLine("cp: " + CommandSpec.Message("cp", dir ? "cannotAccess" : "cannotOpen", ("file", p), ("errno", "Permission denied")));
                        code = 1;
                    }, followTop, a.Has('L'), (abs, why) =>
                    {
                        var p = Typed(new ShellException(abs + ": "), s, src).Path;
                        ctx.Stderr.WriteLine("cp: " + (why == "cyclic" ? CommandSpec.Message("cp", "cyclicLink", ("file", p)) : CommandSpec.Message("cp", "cannotStat", ("file", p), ("errno", why))));
                        code = 1;
                    }, ctx.CancellationToken.ThrowIfCancellationRequested, preserve: a.Has('p') || a.Has('a'));
                    }
                }
                catch (ShellException e) when (e.Message.Contains(" into itself, ") || e.Message.Contains(" to a subdirectory of itself, "))
                {
                    ctx.Stderr.WriteLine($"{ctx.Name}: " + CommandSpec.Message(ctx.Name, "intoItselfPlain", ("source", s), ("dest", shown)));
                    code = 1;
                    continue;
                }
                catch (ShellException e) when (e.Message.EndsWith(VirtualFileSystem.NoSpace))
                {
                    ctx.Stderr.WriteLine($"{ctx.Name}: " + CommandSpec.Message(ctx.Name, "errorWriting", ("file", shown), ("errno", VirtualFileSystem.NoSpace)));
                    code = 1;
                    continue;
                }
                catch (ShellException e)
                {
                    var why = Typed(e, s, src).Reason;
                    ctx.Stderr.WriteLine(move ? "mv: " + CommandSpec.Message("mv", "cannotMove", ("source", s), ("dest", shown), ("errno", why))
                        : "cp: " + CommandSpec.Message("cp", "cannotCreate", ("kind", ctx.Fs.IsDirectory(src) ? "directory" : "regular file"), ("file", shown), ("errno", why)));
                    code = 1;
                    continue;
                }
                if (a.Has('v'))
                {
                    ctx.Stdout.WriteLine($"{(move ? "renamed " : "")}'{s}' -> '{(destIsDir ? destArg.TrimEnd('/') + "/" + VirtualFileSystem.GetName(src) : destArg)}'");
                }
            }
            return Task.FromResult(code);
        };
        shell.Register("cp", copyOrMove);

        // Names the backup: FILE~ for simple, FILE.~N~ one past the highest for numbered, and for existing, numbered only when
        // FILE already has numbered backups.
        // shortcut: Files inside a directory that cp -r merges into are overwritten without a backup.
        static string BackupName(VirtualFileSystem fs, string target, string mode, string suffix)
        {
            var name = VirtualFileSystem.GetName(target);
            var numbers = fs.List(VirtualFileSystem.GetParent(target))
                .Select(n => n.StartsWith(name + ".~", StringComparison.Ordinal) && n.EndsWith('~') && int.TryParse(n[(name.Length + 2)..^1], out var k) && k > 0 ? k : 0)
                .DefaultIfEmpty(0).Max();
            return mode == "simple" || (mode == "existing" && numbers == 0) ? target + suffix : $"{target}.~{numbers + 1}~";
        }

        // cp -r d d/x copies d into d/x, entry by entry, until it meets a directory this copy created, where it stops.
        // Returns false once stopped.
        // shortcut: Entries go in name order, where GNU goes in the directory's own order.
        static bool CopyIntoItself(CommandContext ctx, string from, string to, HashSet<string> created)
        {
            if (!ctx.Fs.Exists(to)) { ctx.Fs.CreateDirectory(to); created.Add(to); }
            foreach (var name in ctx.Fs.List(from).ToList())
            {
                var child = VirtualFileSystem.Normalize(from, name);
                if (created.Contains(child))
                {
                    return false;
                }

                if (!ctx.Fs.IsDirectory(child))
                {
                    ctx.Fs.Copy(child, VirtualFileSystem.Normalize(to, name));
                }
                else if (!CopyIntoItself(ctx, child, VirtualFileSystem.Normalize(to, name), created))
                {
                    return false;
                }
            }
            return true;
        }
        shell.Register("mv", copyOrMove);

        shell.Register("ln", ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("ln"));
            var fs = ctx.Fs;
            bool sym = a.Has('s');
            var ops = a.Positional;
            var into = a.Value('t');
            if (into == null && !a.Has('T') && (ops.Count > 2 || ops.Count == 2 && fs.IsDirectory(ctx.ResolvePath(ops[^1]), !a.Has('n'))))
            {
                into = ops[^1];
            }

            if (ops.Count == 0 || (ops.Count == 1 && a.Has('T') && into == null))
            {
                throw new UsageException(ops.Count == 0 ? CommandSpec.Message("ln", "missingFileOperand") : CommandSpec.Message("ln", "missingDestination", ("file", ops[0])));
            }

            if (into != null && a.Value('t') == null)
            {
                ops = ops.Take(ops.Count - 1).ToList();
            }

            if (into != null && !fs.IsDirectory(ctx.ResolvePath(into)))
            {
                throw new ShellException(a.Value('t') != null && !fs.Exists(ctx.ResolvePath(into)) ? CommandSpec.Message("ln", "failedToAccess", ("file", into), ("errno", fs.WhyMissing(ctx.ResolvePath(into))))
                    : fs.Exists(ctx.ResolvePath(into)) ? CommandSpec.Message("ln", "targetNotDirectory", ("file", into)) : CommandSpec.Message("ln", "targetFailed", ("file", into), ("errno", "No such file or directory")));
            }
            // Pairs of (what the link points to, the link's name). `ln f` links into ".", and `ln f d` into d when d is a directory.
            var pairs = into != null || ops.Count == 1
                ? ops.Select(t => (t, (into == null ? "" : into.TrimEnd('/') + "/") + VirtualFileSystem.GetName(t))).ToList()
                : [(ops[0], ops[1])];
            int code = 0;
            foreach (var (target, name) in pairs)
            {
                var shownName = into == null && ops.Count == 1 ? "./" + name : name;
                var abs = ctx.ResolvePath(name);
                var src = ctx.ResolvePath(target);
                string Fail(string why, bool arrow = true) =>
                    "ln: " + CommandSpec.Message("ln", "createFailed", ("kind", sym ? "symbolic" : "hard"), ("file", shownName), ("arrow", !arrow ? "" : sym ? (target.Length == 0 ? " -> ''" : "") : " => " + QuoteAlways(target)), ("errno", why));
                try
                {
                    if (!sym && !fs.Exists(src, a.Has('L'))) { ctx.Stderr.WriteLine("ln: " + CommandSpec.Message("ln", "failedToAccess", ("file", target), ("errno", fs.WhyMissing(src, a.Has('L'))))); code = 1; continue; }
                    if (!sym && fs.IsDirectory(src)) { ctx.Stderr.WriteLine("ln: " + CommandSpec.Message("ln", "hardLinkDirectory", ("file", target))); code = 1; continue; }
                    if (fs.Exists(abs, follow: false))
                    {
                        if (!a.Has('f')) { ctx.Stderr.WriteLine(Fail("File exists", arrow: false)); code = 1; continue; }
                        if (fs.IsDirectory(abs, follow: false)) { ctx.Stderr.WriteLine("ln: " + CommandSpec.Message("ln", "overwriteDirectory", ("file", name))); code = 1; continue; }
                        if (fs.SameFile(abs, sym ? VirtualFileSystem.Normalize(VirtualFileSystem.GetParent(abs), target) : src))
                        { ctx.Stderr.WriteLine("ln: " + CommandSpec.Message("ln", "sameFile", ("source", target), ("dest", name))); code = 1; continue; }
                        fs.Delete(abs);
                    }
                    if (!sym)
                    {
                        fs.CreateHardLink(src, abs, a.Has('L'));
                    }
                    else
                    {
                        var stored = target;
                        if (a.Has('r') && target.Length > 0)
                        {
                            // With -r, the path runs from the link's real directory to the target's real path.
                            var to = (fs.RealPath(src, out _, existing: false) ?? src).Split('/', StringSplitOptions.RemoveEmptyEntries);
                            var dir = VirtualFileSystem.GetParent(abs);
                            var from = (fs.RealPath(dir, out _) ?? dir).Split('/', StringSplitOptions.RemoveEmptyEntries);
                            int common = 0;
                            while (common < to.Length && common < from.Length && to[common] == from[common])
                            {
                                common++;
                            }

                            stored = string.Join('/', Enumerable.Repeat("..", from.Length - common).Concat(to.Skip(common)));
                            if (stored.Length == 0)
                            {
                                stored = ".";
                            }
                        }
                        fs.CreateSymlink(abs, stored);
                    }
                    if (a.Has('v'))
                    {
                        ctx.Stdout.WriteLine($"{QuoteAlways(shownName)} {(sym ? "->" : "=>")} {QuoteAlways(target)}");
                    }
                }
                catch (ShellException e) { ctx.Stderr.WriteLine(Fail(Reason(e), arrow: Reason(e) != "File exists")); code = 1; }
            }
            return code;
        });

        shell.Register("find", Find.RunAsync);

        shell.Register("tree", ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("tree"));
            int maxDepth = a.Value('L') is { } l ? int.Parse(l) : int.MaxValue;
            var root = a.Positional.FirstOrDefault() ?? ".";
            var abs = ctx.ResolvePath(root);
            if (!ctx.Fs.IsDirectory(abs))
            {
                throw new ShellException(CommandSpec.Message("tree", "errorOpeningDir", ("dir", root)));
            }

            int dirs = 0, files = 0;
            var sb = new StringBuilder(root + "\n");
            void Walk(string dir, string prefix, int depth)
            {
                var entries = ctx.Fs.List(dir).Where(n => a.Has('a') || !n.StartsWith('.'))
                    .Where(n => !a.Has('d') || ctx.Fs.IsDirectory(VirtualFileSystem.Normalize(dir, n), follow: false)).ToList();
                for (int i = 0; i < entries.Count; i++)
                {
                    bool last = i == entries.Count - 1;
                    var child = VirtualFileSystem.Normalize(dir, entries[i]);
                    sb.Append(prefix).Append(last ? "└── " : "├── ").Append(entries[i]).Append(ctx.Fs.IsSymlink(child) ? " -> " + ctx.Fs.ReadLink(child) : "").Append('\n');
                    if (ctx.Fs.IsDirectory(child, follow: false))
                    {
                        dirs++;
                        if (depth < maxDepth)
                        {
                            Walk(child, prefix + (last ? "    " : "│   "), depth + 1);
                        }
                    }
                    else
                    {
                        files++;
                    }
                }
            }
            Walk(abs, "", 1);
            sb.Append($"\n{dirs} director{(dirs == 1 ? "y" : "ies")}").Append(a.Has('d') ? "\n" : $", {files} file{(files == 1 ? "" : "s")}\n");
            ctx.Stdout.Write(sb.ToString());
            return 0;
        });

        shell.Register("stat", ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("stat"));
            int code = 0;
            foreach (var p in a.Positional)
            {
                var abs = ctx.ResolvePath(p);
                bool follow = a.Has('L');
                if (!ctx.Fs.Exists(abs, follow)) { ctx.Stderr.WriteLine("stat: " + CommandSpec.Message("stat", "cannotStat", ("file", p), ("errno", ctx.Fs.WhyMissing(abs, follow)))); code = 1; continue; }
                var st = ctx.Fs.Stat(abs, follow);
                var type = st.IsSymlink ? "symbolic link" : st.IsDirectory ? "directory" : st.Size == 0 ? "regular empty file" : "regular file";
                var named = st.LinkTarget is { } target ? $"{QuoteAlways(p)} -> {QuoteAlways(target)}" : QuoteAlways(p);
                var mode = Convert.ToString(st.Mode, 8).PadLeft(3, '0');
                var rwx = VirtualFileSystem.FormatMode(st);
                var owner = st.Owner;
                var uid = owner == "root" ? "0" : "1000";
                var mtime = st.Modified.ToString("yyyy-MM-dd HH:mm:ss.fffffff00 +0000", CultureInfo.InvariantCulture);
                if (a.Value('c') is { } fmt)
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < fmt.Length; i++)
                    {
                        if (fmt[i] != '%' || i + 1 >= fmt.Length) { sb.Append(fmt[i]); continue; }
                        sb.Append(fmt[++i] switch
                        {
                            'n' => p,
                            'N' => named,
                            's' => st.Size.ToString(),
                            'F' => type,
                            'a' => mode,
                            'A' => rwx,
                            'U' => owner,
                            'G' => owner,
                            'u' => uid,
                            'g' => uid,
                            'y' => mtime,
                            'Y' => new DateTimeOffset(st.Modified).ToUnixTimeSeconds().ToString(),
                            'b' => st.Blocks.ToString(),
                            'B' => "512",
                            'h' => st.Links.ToString(),
                            'i' => (Math.Abs(abs.GetHashCode()) % 1000000).ToString(),
                            '%' => "%",
                            var c => "%" + c,
                        });
                    }
                    ctx.Stdout.WriteLine(sb.ToString());
                    continue;
                }
                ctx.Stdout.Write(
                    $"  File: {p}{(st.IsSymlink ? " -> " + st.LinkTarget : "")}\n  Size: {st.Size,-10}\tBlocks: {st.Blocks,-10} IO Block: 4096   {type}\n" +
                    $"Access: ({mode.PadLeft(4, '0')}/{rwx})  Uid: ({uid,5}/{owner,8})   Gid: ({uid,5}/{owner,8})\n" +
                    $"Modify: {mtime}\nChange: {mtime}\n");
            }
            return code;
        });

        shell.Register("du", ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("du"));
            int maxDepth = a.Has('s') ? 0 : a.Value('d') is { } d ? int.Parse(d) : int.MaxValue;
            string Fmt(long kb) => !a.Has('h') ? kb.ToString()
                : kb < 10 ? $"{kb:0.0}K" : kb < 1024 ? $"{kb}K" : kb < 1024 * 1024 ? $"{kb / 1024.0:0.#}M" : $"{kb / 1048576.0:0.#}G";
            long total = 0;
            int code = 0;
            long Walk(string abs, string display, int depth)
            {
                if (!ctx.Fs.IsDirectory(abs, follow: false))
                {
                    long kb = ctx.Fs.Stat(abs, follow: false).Blocks / 2;
                    if (a.Has('a') && depth <= maxDepth || depth == 0)
                    {
                        ctx.Stdout.WriteLine($"{Fmt(kb)}\t{display}");
                    }

                    return kb;
                }
                long sum = 4;
                foreach (var n in ctx.Fs.List(abs))
                {
                    sum += Walk(VirtualFileSystem.Normalize(abs, n), display.TrimEnd('/') + "/" + n, depth + 1);
                }

                if (depth <= maxDepth)
                {
                    ctx.Stdout.WriteLine($"{Fmt(sum)}\t{display}");
                }

                return sum;
            }
            foreach (var p in a.Positional.DefaultIfEmpty("."))
            {
                var abs = ctx.ResolvePath(p);
                if (!ctx.Fs.Exists(abs, follow: false)) { ctx.Stderr.WriteLine("du: " + CommandSpec.Message("du", "cannotAccess", ("file", p), ("errno", "No such file or directory"))); code = 1; continue; }
                total += Walk(abs, p, 0);
            }
            if (a.Has('c'))
            {
                ctx.Stdout.WriteLine($"{Fmt(total)}\ttotal");
            }

            return code;
        });

        shell.Register("df", ctx =>
        {
            bool h = ctx.Args.Any(x => x.StartsWith('-') && x.Contains('h'));
            // The disk is the file system's capacity and what its files really hold.
            long size = ctx.Fs.Capacity, used = ctx.Fs.UsedBytes, avail = Math.Max(0, size - used);
            int pct = size == 0 ? 0 : (int)Math.Ceiling(used * 100.0 / size);
            static string H(long b)
            {
                if (b < 1024)
                {
                    return b.ToString();
                }

                double v = b; int u = 0;
                do { v /= 1024; u++; } while (Math.Ceiling(v) >= 1024 && u < 4);
                return (v < 10 ? (Math.Ceiling(v * 10) / 10).ToString("0.0") : Math.Ceiling(v).ToString("0")) + "KMGT"[u - 1]; // df -h rounds up.
            }
            ctx.Stdout.Write(h
                ? $"Filesystem      Size  Used Avail Use% Mounted on\n/dev/sda1      {H(size),5} {H(used),5} {H(avail),5} {pct,3}% /\ntmpfs           3.9G     0  3.9G   0% /dev/shm\n"
                : $"Filesystem     1K-blocks    Used Available Use% Mounted on\n/dev/sda1      {size / 1024,10} {(used + 1023) / 1024,7} {avail / 1024,9} {pct,3}% /\ntmpfs            4007440       0   4007440   0% /dev/shm\n");
            return 0;
        });

        shell.Register("chmod", Chmod.Run);

        CommandHandler chown = ctx =>
        {
            var files = ctx.Args.Where(x => !x.StartsWith('-')).Skip(1).ToList(); // The first operand is the owner.
            if (files.Count == 0)
            {
                throw new UsageException(CommandSpec.Message(ctx.Name, "missingOperand"));
            }

            var owner = ctx.Args.First(x => !x.StartsWith('-')).Split(':')[0];
            int code = 0;
            foreach (var f in files)
            {
                var path = ctx.ResolvePath(f);
                if (!ctx.Fs.Exists(path)) { ctx.Stderr.WriteLine($"{ctx.Name}: " + CommandSpec.Message(ctx.Name, "cannotAccess", ("file", f), ("reason", ctx.Fs.WhyMissing(path)))); code = 1; continue; }
                try { ctx.Fs.SetOwner(path, owner.Length > 0 ? owner : ctx.Fs.Stat(path).Owner, ctx.Args.Contains("-R")); }
                catch (ShellException) { ctx.Stderr.WriteLine($"{ctx.Name}: changing ownership of '{f}': Operation not permitted"); code = 1; }
            }
            return Task.FromResult(code);
        };
        shell.Register("chown", chown);
        shell.Register("chgrp", chown);

        CommandHandler pager = ctx =>
        {
            int code = 0;
            foreach (var (_, text) in Inputs(ctx, ctx.Args.Where(x => !x.StartsWith('-') && !x.StartsWith('+')).ToList(), () => code = 1, streams: true))
            {
                ctx.Stdout.Write(text);
            }

            return Task.FromResult(code);
        };
        shell.Register("less", pager);
        shell.Register("more", pager);

        shell.Register("file", ctx =>
        {
            int code = 0;
            foreach (var p in ctx.Args.Where(x => !x.StartsWith('-')))
            {
                ctx.Budget.Check(ctx.CancellationToken); // Each file is read whole (400 of 1 MB took 9 s), so the clock every file.
                var abs = ctx.ResolvePath(p);
                string desc;
                if (!ctx.Fs.Exists(abs)) { desc = CommandSpec.Message("file", "cannotOpen", ("file", p)); code = 1; }
                else if (ctx.Fs.IsDirectory(abs))
                {
                    desc = "directory";
                }
                else
                {
                    var data = ctx.Fs.ReadAllBytes(abs);
                    var t = Encoding.UTF8.GetString(data);
                    desc = t.Length == 0 ? "empty"
                        : MarkdownConverter.FileType(data) is { } magic ? magic
                        : t.StartsWith("\u007fELF") ? "ELF 64-bit LSB pie executable, x86-64, version 1 (SYSV), dynamically linked, stripped"
                        : t.StartsWith("#!") ? (t.Contains("python") ? "Python script" : "Bourne-Again shell script") + ", ASCII text executable"
                        : LooksJson(t) ? "JSON text data"
                        : t.Contains('\0') || !Encoding.UTF8.GetBytes(t).AsSpan().SequenceEqual(data) ? "data" // NUL bytes or invalid UTF-8 make it data.
                        : t.Any(c => c > 127) ? "Unicode text, UTF-8 text" : "ASCII text";
                }
                ctx.Stdout.WriteLine($"{p}: {desc}");
            }
            return code;
        });
    }
}

/// <summary>
/// Implements <c>chmod</c> with octal (755) and symbolic (u+x, go-w, a=r, +x) modes, and the options -R, -v and -c.
/// </summary>
internal static class Chmod
{
    public static Task<int> Run(CommandContext ctx)
    {
        bool recursive = false, verbose = false, changes = false, quiet = false;
        string? spec = null, reference = null;
        var files = new List<string>();
        var args = new Queue<string>(ctx.Args);
        while (args.TryDequeue(out var arg))
        {
            if (arg == "--reference" || arg.StartsWith("--reference=", StringComparison.Ordinal))
            {
                if (arg == "--reference" && args.Count == 0)
                {
                    throw new UsageException(CommandSpec.Message("chmod", "referenceNeedsArgument"));
                }

                reference = arg.Contains('=') ? arg[12..] : args.Dequeue();
            }
            else if (arg is "-R" or "--recursive")
            {
                recursive = true;
            }
            else if (arg is "-v" or "--verbose")
            {
                verbose = true;
            }
            else if (arg is "-c" or "--changes")
            {
                changes = true;
            }
            else if (arg is "-f" or "--silent" or "--quiet")
            {
                quiet = true;
            }
            else if (arg.StartsWith("--") && arg.Length > 2)
            {
                throw new UsageException(CommandSpec.Message("chmod", "unrecognizedOption", ("option", arg)));
            }
            else if (arg.Length > 1 && arg[0] == '-' && arg.FirstOrDefault(c => !"-rwxXstugoa+=,01234567".Contains(c)) is var bad and not '\0')
            {
                throw new UsageException(CommandSpec.Message("chmod", "invalidOption", ("option", bad.ToString())));
            }
            else if (spec == null && reference == null)
            {
                spec = arg; // The mode may look like an option, such as -x or -w.
            }
            else
            {
                files.Add(arg);
            }
        }
        if (reference != null)
        {
            // With --reference, the mode bits come from that file instead of a mode argument.
            var rpath = ctx.ResolvePath(reference);
            if (!ctx.Fs.Exists(rpath))
            {
                ctx.Stderr.WriteLine("chmod: " + CommandSpec.Message("chmod", "cannotStatReference", ("file", reference), ("reason", ctx.Fs.WhyMissing(rpath))));
                return Task.FromResult(1);
            }
            spec = Convert.ToString(ctx.Fs.Stat(rpath).Mode & 0xFFF, 8);
            if (files.Count == 0)
            {
                throw new UsageException(CommandSpec.Message("chmod", "missingOperand"));
            }
        }
        if (spec == null || files.Count == 0)
        {
            throw new UsageException(spec == null ? CommandSpec.Message("chmod", "missingOperand") : CommandSpec.Message("chmod", "missingOperandAfter", ("operand", spec)));
        }

        int code = 0;
        void Apply(string display, string path)
        {
            var st = ctx.Fs.Stat(path);
            var mode = Parse(spec, st.Mode, st.IsDirectory, ctx.Fs.Umask);
            try { ctx.Fs.Chmod(path, mode); }
            catch (ShellException) { if (!quiet) { ctx.Stderr.WriteLine("chmod: " + CommandSpec.Message("chmod", "cannotChangePermissions", ("file", display))); } code = 1; return; }
            string Fmt(int m) => $"{Convert.ToString(m, 8).PadLeft(4, '0')} ({VirtualFileSystem.FormatMode(st.IsDirectory, m)[1..]})";
            if (mode != st.Mode && (verbose || changes))
            {
                ctx.Stdout.WriteLine($"mode of '{display}' changed from {Fmt(st.Mode)} to {Fmt(mode)}");
            }
            else if (mode == st.Mode && verbose)
            {
                ctx.Stdout.WriteLine($"mode of '{display}' retained as {Fmt(mode)}");
            }

            if (recursive && st.IsDirectory && ctx.Fs.CanRead(path))
            {
                foreach (var n in ctx.Fs.List(path))
                {
                    var shown = display.TrimEnd('/') + "/" + n;
                    // As in chmod -R, links met on the way are left alone.
                    if (!ctx.Fs.IsSymlink(VirtualFileSystem.Normalize(path, n)))
                    {
                        Apply(shown, VirtualFileSystem.Normalize(path, n));
                    }
                    else if (verbose)
                    {
                        ctx.Stdout.WriteLine($"neither symbolic link '{shown}' nor referent has been changed");
                    }
                }
            }
        }
        foreach (var f in files)
        {
            var path = ctx.ResolvePath(f);
            if (!ctx.Fs.Exists(path)) { ctx.Stderr.WriteLine("chmod: " + CommandSpec.Message("chmod", "cannotAccess", ("file", f), ("reason", ctx.Fs.WhyMissing(path)))); code = 1; continue; }
            Apply(f, path);
        }
        return Task.FromResult(code);
    }

    /// <summary>
    /// Applies an octal or symbolic mode to a file's mode bits.
    /// </summary>
    /// <param name="spec">The mode: octal, or comma-separated symbolic clauses.</param>
    /// <param name="mode">The current mode bits.</param>
    /// <param name="isDir">Whether the file is a directory, which X needs.</param>
    /// <param name="umask">The umask. With no u, g, o or a, the bits the umask covers are left alone.</param>
    /// <returns>The new mode bits.</returns>
    /// <exception cref="ShellException"><paramref name="spec"/> is not a valid mode.</exception>
    public static int Parse(string spec, int mode, bool isDir, int umask = 0)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(spec, "^[0-7]{1,4}$"))
        {
            return Convert.ToInt32(spec, 8);
        }

        foreach (var clause in spec.Split(','))
        {
            var m = System.Text.RegularExpressions.Regex.Match(clause, "^([ugoa]*)([-+=])([rwxXt]*)$");
            if (!m.Success)
            {
                throw new ShellException(CommandSpec.Message("chmod", "invalidMode", ("mode", spec)));
            }

            var who = m.Groups[1].Value is "" or "a" ? "ugo" : m.Groups[1].Value.Replace("a", "ugo");
            int bits = 0;
            bool sticky = false;
            foreach (var c in m.Groups[3].Value)
            {
                switch (c)
                {
                    case 'r': bits |= 4; break;
                    case 'w': bits |= 2; break;
                    case 'x': bits |= 1; break;
                    case 'X': if (isDir || (mode & 0b001_001_001) != 0) { bits |= 1; } break;
                    case 't': sticky = true; break;
                }
            }

            int mask = 0, clear = 0;
            foreach (var w in who)
            {
                int shift = w == 'u' ? 6 : w == 'g' ? 3 : 0;
                mask |= bits << shift;
                clear |= 7 << shift;
            }
            if (m.Groups[1].Value == "")
            {
                mask &= ~umask;
            }

            int stickyBit = sticky ? 0x200 : 0;
            mode = m.Groups[2].Value switch
            {
                "+" => mode | mask | stickyBit,
                "-" => mode & ~(mask | stickyBit),
                _ => (mode & ~(m.Groups[1].Value == "" ? clear & ~umask : clear)) | mask | stickyBit,
            };
        }
        return mode;
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Implements <c>find</c> with full expressions: <c>( ) ! -not -a -o</c>, tests, and actions (<c>-print</c>, <c>-print0</c>,
/// <c>-exec</c>, <c>-delete</c>).
/// </summary>
internal sealed class Find
{
    // Counted, so deep nesting ends the same way on a small or a big stack; Enter also checks the stack.
    private readonly CallBudget.Nesting _nest = CallBudget.Depth(10_000, static () => new LimitExceeded("maximum nesting level exceeded", "nesting"));

    /// <summary>
    /// One entry that the walk visits.
    /// </summary>
    /// <param name="Follow">
    /// Whether tests see what a symbolic link leads to (with <c>-L</c>, or <c>-H</c> for a starting point) rather than the link itself.
    /// </param>
    private sealed record Entry(string Abs, string Name, string Display, int Depth, string Start, bool Follow);
    private sealed class QuitSignal : Exception;
    private delegate Task<bool> Pred(Entry e);

    private readonly CommandContext _ctx;
    private List<string> _args = [];
    private int _p, _maxDepth = int.MaxValue, _minDepth;
    private bool _hasAction, _prune;
    private readonly List<string> _deletes = [];
    private readonly List<(List<string> Cmd, List<string> Paths)> _batches = [];

    private Find(CommandContext ctx) => this._ctx = ctx;

    public static Task<int> RunAsync(CommandContext ctx) => new Find(ctx).RunCoreAsync();

    private async Task<int> RunCoreAsync()
    {
        // When -version (or --version) appears anywhere in the expression, print the version and run nothing.
        if (this._ctx.Args.Any(x => x is "-version" or "--version")) { this._ctx.Stdout.WriteLine(CommandSpec.Of("find").Version); return 0; }
        // -P (the default) never follows symbolic links, -H follows only those named as starting points, and -L follows all of them.
        var options = this._ctx.Args.TakeWhile(x => x is "-P" or "-H" or "-L").ToList();
        char mode = options.LastOrDefault("-P")[1];
        var starts = this._ctx.Args.Skip(options.Count).TakeWhile(x => !x.StartsWith('-') && x != "!" && x != "(").ToList();
        this._args = this._ctx.Args.Skip(options.Count + starts.Count).ToList();
        if (starts.Count == 0)
        {
            starts.Add(".");
        }

        Pred expr = this._args.Count == 0 ? _ => Task.FromResult(true) : this.ParseOr();
        if (this._p < this._args.Count)
        {
            throw new ShellException(CommandSpec.Message("find", "unexpected", ("token", this._args[this._p])));
        }

        int code = 0;
        var fs = this._ctx.Fs;
        var above = new List<(string Real, string Display)>(); // The directories being walked, so that -L stops at a link that leads back up.
        async Task Walk(string abs, string display, int depth, string start, bool follow)
        {
            this._ctx.CancellationToken.ThrowIfCancellationRequested(); // -L can make the walk far bigger than the tree, so the call's time limit is checked here.
            this._prune = false;
            bool dir = fs.IsDirectory(abs, follow);
            var real = dir && follow ? fs.RealPath(abs, out _) ?? abs : abs;
            if (dir && follow && above.FirstOrDefault(a => a.Real == real) is { Display: { } loop })
            {
                this._ctx.Stderr.WriteLine("find: " + CommandSpec.Message("find", "loop", ("dir", display), ("loop", loop)));
                code = 1;
                return;
            }
            if (depth >= this._minDepth && await expr(new Entry(abs, VirtualFileSystem.GetName(abs), display, depth, start, follow)).ConfigureAwait(false) && !this._hasAction)
            {
                this._ctx.Stdout.WriteLine(display);
            }

            if (this._prune || depth >= this._maxDepth || !dir)
            {
                return;
            }

            IReadOnlyList<string> names;
            try { names = fs.List(abs); }
            catch (ShellException) { this._ctx.Stderr.WriteLine("find: " + CommandSpec.Message("find", "cannotRead", ("file", display), ("errno", "Permission denied"))); code = 1; return; }
            above.Add((real, display));
            foreach (var name in names)
            {
                await Walk(VirtualFileSystem.Normalize(abs, name), display.EndsWith('/') ? display + name : display + "/" + name, depth + 1, start, mode == 'L').ConfigureAwait(false);
            }

            above.RemoveAt(above.Count - 1);
        }
        try
        {
            foreach (var s in starts)
            {
                var abs = this._ctx.ResolvePath(s);
                bool follow = mode != 'P' || s.EndsWith('/');
                if (!fs.Exists(abs, follow) && !fs.Exists(abs, follow: false)) { this._ctx.Stderr.WriteLine("find: " + CommandSpec.Message("find", "cannotRead", ("file", s), ("errno", fs.WhyMissing(abs, follow)))); code = 1; continue; }
                await Walk(abs, s, 0, s, follow).ConfigureAwait(false);
            }
        }
        catch (QuitSignal) { }
        foreach (var (cmd, paths) in this._batches)
        {
            if (paths.Count > 0 && await this._ctx.InvokeAsync(cmd.SelectMany(x => x == "{}" ? paths : [x]).ToList()).ConfigureAwait(false) != 0)
            {
                code = 1;
            }
        }

        foreach (var path in this._deletes.OrderByDescending(p => p.Length))
        {
            if (this._ctx.Fs.Exists(path, follow: false))
            {
                this._ctx.Fs.Delete(path, recursive: true);
            }
        }

        return code;
    }

    private bool Is(string s) => this._p < this._args.Count && this._args[this._p] == s;

    // A chain of -o or -a is one list, and repeated !s are counted. Nested closures, as deep as the chain is long, overflowed the stack.
    private Pred ParseOr()
    {
        var parts = new List<Pred> { this.ParseAnd() };
        while (this.Is("-o") || this.Is("-or"))
        {
            if (++this._p >= this._args.Count)
            {
                throw new ShellException(CommandSpec.Message("find", "expectedExpression", ("token", this._args[this._p - 1])));
            }

            parts.Add(this.ParseAnd());
        }
        if (parts.Count == 1)
        {
            return parts[0];
        }

        return async e => { Shell.CheckStack(); foreach (var p in parts) { if (await p(e).ConfigureAwait(false)) { return true; } } return false; };
    }

    private Pred ParseAnd()
    {
        var parts = new List<Pred> { this.ParseNot() };
        while (this._p < this._args.Count && !this.Is("-o") && !this.Is("-or") && !this.Is(")"))
        {
            if ((this.Is("-a") || this.Is("-and")) && ++this._p >= this._args.Count)
            {
                throw new ShellException(CommandSpec.Message("find", "expectedExpression", ("token", this._args[this._p - 1])));
            }

            parts.Add(this.ParseNot());
        }
        if (parts.Count == 1)
        {
            return parts[0];
        }

        return async e => { Shell.CheckStack(); foreach (var p in parts) { if (!await p(e).ConfigureAwait(false)) { return false; } } return true; };
    }

    private Pred ParseNot()
    {
        using var level = this._nest.Enter();
        bool negate = false;
        while (this.Is("!") || this.Is("-not")) { this._p++; negate = !negate; }
        if (negate) { var inner = this.ParseNot(); return async e => !await inner(e).ConfigureAwait(false); }
        if (this.Is("("))
        {
            this._p++;
            var inner = this.ParseOr();
            if (!this.Is(")"))
            {
                throw new ShellException(CommandSpec.Message("find", "expectedParen"));
            }

            this._p++;
            return inner;
        }
        return this.Primary();
    }

    private static Task<bool> T(bool b) => Task.FromResult(b);

    private static readonly Dictionary<char, string> s_timeFormats = new()
    {
        ['Y'] = "yyyy", ['m'] = "MM", ['d'] = "dd", ['H'] = "HH", ['M'] = "mm", ['S'] = "ss'.0000000000'", ['T'] = "HH:mm:ss'.0000000000'",
        ['F'] = "yyyy-MM-dd", ['+'] = "yyyy-MM-dd'+'HH:mm:ss'.0000000000'", ['a'] = "ddd", ['b'] = "MMM", ['y'] = "yy", ['D'] = "MM/dd/yy", ['R'] = "HH:mm",
    };

    /// <summary>
    /// Gets the entry's status: what a link leads to when following links, unless it leads nowhere, in which case the link
    /// itself (as <c>find -L</c> does).
    /// </summary>
    private FileStat Stat(Entry e) => this._ctx.Fs.Stat(e.Abs, e.Follow && this._ctx.Fs.Exists(e.Abs));

    private static char Type(FileStat st) => st.IsSymlink ? 'l' : st.IsDirectory ? 'd' : 'f';

    private static readonly Regex s_printfSpec = new(@"\G%([-+ #0]*)(\d*)(?:\.(\d+))?");

    /// <summary>
    /// Formats an entry for <c>find -printf</c>: <c>%p %f %h %P %s %d %y %m %M %u %g %k %t %T@ %Tk</c> and the like, each with an
    /// optional width, plus the <c>\n \t \0</c> escapes.
    /// </summary>
    private string Printf(string fmt, Entry e)
    {
        var st = this.Stat(e);
        var inv = CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        int i = 0, n = fmt.Length;
        while (i < n)
        {
            char c = fmt[i];
            if (c == '\\' && i + 1 < n)
            {
                sb.Append(fmt[i + 1] switch { 'n' => "\n", 't' => "\t", '0' => "\0", '\\' => "\\", 'r' => "\r", var o => "\\" + o });
                i += 2;
                continue;
            }
            if (c != '%' || i + 1 >= n) { sb.Append(c); i++; continue; }
            var m = s_printfSpec.Match(fmt, i);
            int j = i + m.Length;
            if (j >= n) { sb.Append(fmt[i..]); break; }
            char d = fmt[j++];
            if (d == '%') { sb.Append('%'); i = j; continue; }
            string value;
            if (d is 'T' or 'A' or 'C')
            {
                char k = j < n ? fmt[j] : '\0';
                j++;
                value = k == '@' ? (new DateTimeOffset(st.Modified).ToUnixTimeMilliseconds() / 1000.0).ToString("F10", inv)
                    : s_timeFormats.TryGetValue(k, out var tf) ? st.Modified.ToString(tf, inv) : "%" + d + k;
            }
            else if (d == 't')
            {
                value = st.Modified.ToString("ddd MMM dd HH:mm:ss'.0000000000' yyyy", inv);
            }
            else
            {
                var trimmed = e.Display.TrimEnd('/');
                var baseName = trimmed.Length == 0 ? "/" : trimmed[(trimmed.LastIndexOf('/') + 1)..];
                value = d switch
                {
                    'p' => e.Display,
                    'f' => e.Depth == 0 ? baseName : e.Name,
                    'h' => trimmed.Contains('/') ? (e.Display[..e.Display.LastIndexOf('/')] is var h && h.Length > 0 ? h : "/") : ".",
                    'P' => e.Depth > 0 ? e.Display[e.Start.Length..].TrimStart('/') : "",
                    'H' => e.Start,
                    's' => st.Size.ToString(inv),
                    'd' => e.Depth.ToString(inv),
                    'y' => Type(st).ToString(),
                    'Y' => Type(this.Stat(e with { Follow = true })).ToString(),
                    'l' => st.LinkTarget ?? "",
                    'm' => Convert.ToString(st.Mode & 0xFFF, 8),
                    'M' => VirtualFileSystem.FormatMode(st),
                    'u' or 'g' => st.Owner,
                    'n' => st.Links.ToString(inv),
                    'k' => ((st.Size + 4095) / 4096 * 4).ToString(inv),
                    'b' => ((st.Size + 4095) / 4096 * 8).ToString(inv),
                    _ => "%" + d,
                };
            }
            int width = m.Groups[2].Length > 0 ? int.Parse(m.Groups[2].Value, inv) : 0;
            sb.Append(m.Groups[1].Value.Contains('-') ? value.PadRight(width) : value.PadLeft(width));
            i = j;
        }
        return sb.ToString();
    }

    private Pred Primary()
    {
        var tok = this._args[this._p++];
        string Arg() => this._p < this._args.Count ? this._args[this._p++] : throw new ShellException(CommandSpec.Message("find", "missingArgument", ("predicate", tok)));
        var fs = this._ctx.Fs;
        switch (tok)
        {
            case "-name" or "-iname":
            {
                var re = this._ctx.Shell.Timed(Glob.ToRegex(Arg(), ignoreCase: tok == "-iname"));
                return e => T(re.IsMatch(e.Name));
            }
            case "-path" or "-ipath" or "-wholename":
            {
                var re = this._ctx.Shell.Timed(Glob.ToRegex(Arg(), ignoreCase: tok == "-ipath", slashes: true));
                return e => T(re.IsMatch(e.Display));
            }
            case "-regex":
            {
                var re = new Regex("^(?:" + Arg() + ")$", RegexOptions.None, Shell.RegexTimeout);
                return e => T(re.IsMatch(e.Display));
            }
            case "-type" or "-xtype":
            {
                var t = Arg();
                if (t is not ("f" or "d" or "l"))
                {
                    throw new ShellException(CommandSpec.Message("find", "unknownType", ("predicate", tok), ("value", t)));
                }
                // -xtype tests the other view of a link: what it leads to under -P, or the link itself under -L.
                return e => T(Type(this.Stat(tok == "-type" ? e : e with { Follow = !e.Follow })) == t[0]);
            }
            case "-maxdepth": this._maxDepth = int.Parse(Arg()); return _ => T(true);
            case "-mindepth": this._minDepth = int.Parse(Arg()); return _ => T(true);
            case "-mmin" or "-mtime":
            {
                var spec = Arg();
                if (!double.TryParse(spec.Length > 0 && spec[0] is '+' or '-' ? spec[1..] : spec, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n))
                {
                    throw new ShellException(CommandSpec.Message("find", "invalidArgument", ("value", spec), ("predicate", tok)));
                }

                double unit = tok == "-mmin" ? 1 : 1440;
                return e =>
                {
                    var age = (fs.Clock() - this.Stat(e).Modified).TotalMinutes / unit;
                    return T(spec[0] == '-' ? age < n : spec[0] == '+' ? age > n : Math.Floor(age) == n);
                };
            }
            case "-newer":
            {
                var reference = Arg();
                var refAbs = this._ctx.ResolvePath(reference);
                if (!fs.Exists(refAbs))
                {
                    throw new ShellException(CommandSpec.Message("find", "cannotRead", ("file", reference), ("errno", fs.WhyMissing(refAbs))));
                }

                var refTime = fs.Stat(refAbs).Modified;
                return e => T(this.Stat(e).Modified > refTime);
            }
            case "-size":
            {
                var spec = Arg();
                var m = Regex.Match(spec, @"^([+-]?)(\d+)([cwbkMG]?)$");
                if (Regex.Match(spec, @"^[+-]?\d+(\D)") is { Success: true } bad && !m.Success)
                {
                    throw new ShellException(CommandSpec.Message("find", "invalidSizeType", ("unit", bad.Groups[1].Value)));
                }

                if (!m.Success)
                {
                    throw new ShellException(CommandSpec.Message("find", "invalidArgument", ("value", spec), ("predicate", "-size")));
                }

                long unit = m.Groups[3].Value switch { "c" => 1, "w" => 2, "k" => 1024, "M" => 1 << 20, "G" => 1 << 30, _ => 512 };
                long n = long.Parse(m.Groups[2].Value);
                return e =>
                {
                    if (this.Stat(e).IsDirectory)
                    {
                        return T(false);
                    }

                    long size = (this.Stat(e).Size + unit - 1) / unit;
                    return T(m.Groups[1].Value == "+" ? size > n : m.Groups[1].Value == "-" ? size < n : size == n);
                };
            }
            case "-links":
            {
                var spec = Arg();
                if (!Regex.IsMatch(spec, @"^[+-]?\d+$"))
                {
                    throw new ShellException(CommandSpec.Message("find", "invalidArgument", ("value", spec), ("predicate", "-links")));
                }

                long n = long.Parse(spec.TrimStart('+', '-'), CultureInfo.InvariantCulture);
                return e => T(this.Stat(e).Links is var l && (spec[0] == '+' ? l > n : spec[0] == '-' ? l < n : l == n));
            }
            case "-empty": return e => T(this.Stat(e) is var st && st.IsDirectory ? fs.List(e.Abs).Count == 0 : !st.IsSymlink && st.Size == 0);
            case "-true": return _ => T(true);
            case "-false": return _ => T(false);
            case "-print":
                this._hasAction = true;
                return e => { this._ctx.Stdout.WriteLine(e.Display); return T(true); };
            case "-print0":
                this._hasAction = true;
                return e => { this._ctx.Stdout.Write(e.Display + "\0"); return T(true); };
            case "-printf":
            {
                this._hasAction = true;
                var fmt = Arg();
                return e => { this._ctx.Stdout.Write(this.Printf(fmt, e)); return T(true); };
            }
            case "-quit": return _ => throw new QuitSignal();
            case "-prune": return _ => { this._prune = true; return T(true); };
            case "-delete":
                this._hasAction = true;
                return e => { this._deletes.Add(e.Abs); return T(true); };
            case "-exec" or "-execdir" or "-ok":
            {
                this._hasAction = true;
                var cmd = new List<string>();
                while (this._p < this._args.Count && this._args[this._p] != ";" && !(this._args[this._p] == "+" && cmd.Count > 0 && cmd[^1] == "{}"))
                {
                    cmd.Add(this._args[this._p++]);
                }

                if (this._p >= this._args.Count)
                {
                    throw new ShellException(CommandSpec.Message("find", "missingArgument", ("predicate", tok)));
                }

                if (cmd.Count == 0)
                {
                    throw new ShellException(CommandSpec.Message("find", "invalidArgument", ("value", this._args[this._p]), ("predicate", tok)));
                }

                if (this._args[this._p++] == "+")
                {
                    var batch = (cmd, new List<string>());
                    this._batches.Add(batch);
                    return e => { batch.Item2.Add(e.Display); return T(true); };
                }
                return async e => await this._ctx.InvokeAsync(cmd.Select(x => x.Replace("{}", e.Display)).ToList()).ConfigureAwait(false) == 0;
            }
            default:
                throw new ShellException(CommandSpec.Message("find", "unknownPredicate", ("predicate", tok)));
        }
    }
}

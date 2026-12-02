// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Implements <c>awk</c>: patterns, ranges, <c>BEGIN</c>/<c>END</c>, fields, associative arrays, <c>if</c>/<c>while</c>/<c>do</c>/<c>for</c>/<c>for-in</c>,
/// <c>print</c>/<c>printf</c> (including <c>&gt;</c> and <c>&gt;&gt;</c> to files), user-defined functions, <c>getline</c> (from the input or
/// from a file), <c>RS</c> (one character, a regular expression, or "" for paragraph mode) and the common built-in functions.
/// </summary>
/// <remarks>
/// <para>
/// This mirrors python/src/topwater/commands/awk.py.
/// </para>
/// <para>
/// shortcut: There are no pipes to or from commands (<c>print | "cmd"</c>, <c>"cmd" | getline</c>); add them if agents need them.
/// </para>
/// </remarks>
internal static class Awk
{
    public static void Register(Shell shell) => shell.Register("awk", ctx => new AwkRunner(ctx).RunAsync());
}

internal readonly struct AV
{
    // The kind K is 0 for a number, 1 for a string, 2 for a strnum (input data, numeric when it looks numeric) and 3 for
    // an uninitialized value.
    public readonly string? S;
    public readonly double N;
    public readonly byte K;
    private AV(string? s, double n, byte k) { this.S = s; this.N = n; this.K = k; }
    public static AV Num(double n) => new(null, n, 0);
    public static AV Str(string s) => new(s, 0, 1);
    public static AV StrNum(string s) => new(s, 0, 2);
    public static readonly AV Uninit = new("", 0, 3);
    public static AV Bool(bool b) => Num(b ? 1 : 0);

    private static readonly Regex s_numRe = new(@"^\s*[-+]?(\d+\.?\d*([eE][-+]?\d+)?|\.\d+([eE][-+]?\d+)?)\s*$");
    private static readonly Regex s_leadRe = new(@"^\s*[-+]?(\d+\.?\d*([eE][-+]?\d+)?|\.\d+([eE][-+]?\d+)?)");

    public bool LooksNumeric => this.K == 2 && s_numRe.IsMatch(this.S!);
    public bool IsNumeric => this.K is 0 or 3 || this.LooksNumeric;

    public double ToNum()
    {
        if (this.K == 0)
        {
            return this.N;
        }

        if (this.K == 3)
        {
            return 0;
        }

        var m = s_leadRe.Match(this.S!);
        return m.Success ? double.Parse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture) : 0;
    }

    public string ToStr() => this.K == 0 ? AwkFormat.Number(this.N) : this.S!;
    public bool Truthy => this.K switch { 0 => this.N != 0, 1 => this.S!.Length > 0, 2 => this.LooksNumeric ? this.ToNum() != 0 : this.S!.Length > 0, _ => false };
}

internal static class AwkFormat
{
    /// <summary>
    /// Formats a number for output. As in gawk, an integral value prints as an integer however large it is; any other value
    /// uses the given %g-style format.
    /// </summary>
    public static string Number(double v, string? fmt = null, long max = long.MaxValue) =>
        double.IsFinite(v) && v == Math.Floor(v)
            ? (Math.Abs(v) < 9e18 ? ((long)v).ToString(CultureInfo.InvariantCulture) : new System.Numerics.BigInteger(v).ToString(CultureInfo.InvariantCulture))
            : fmt == null ? G(v, 6, false) : Sprintf(fmt, [AV.Num(v)], max);

    public static string E(double v, int prec, bool upper)
    {
        var s = v.ToString((upper ? "E" : "e") + prec, CultureInfo.InvariantCulture); // For example 1.234560e+005.
        int i = s.IndexOfAny(['e', 'E']);
        int exp = int.Parse(s[(i + 1)..], CultureInfo.InvariantCulture);
        return s[..(i + 1)] + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);
    }

    public static string G(double v, int prec, bool upper, bool alt = false)
    {
        if (double.IsNaN(v))
        {
            return "-nan"; // shortcut: mawk shows x86's default NaN (0/0, x%0, log(-1)) as -nan, but a negated NaN would print as nan.
        }

        if (double.IsInfinity(v))
        {
            return v > 0 ? "inf" : "-inf";
        }

        if (v == 0)
        {
            return "0";
        }

        int p = prec == 0 ? 1 : prec;
        var e = E(v, p - 1, upper);
        int x = int.Parse(e[(e.IndexOfAny(['e', 'E']) + 1)..], CultureInfo.InvariantCulture);
        string r;
        if (x < -4 || x >= p)
        {
            int i = e.IndexOfAny(['e', 'E']);
            var mant = e[..i];
            if (!alt && mant.Contains('.'))
            {
                mant = mant.TrimEnd('0').TrimEnd('.');
            }

            r = mant + e[i..];
        }
        else
        {
            r = v.ToString("F" + (p - 1 - x), CultureInfo.InvariantCulture);
            if (!alt && r.Contains('.'))
            {
                r = r.TrimEnd('0').TrimEnd('.');
            }
        }
        return r;
    }

    private static readonly Regex s_spec = new(@"%([-+ #0]*)(\*|\d+)?(?:\.(\*|\d*))?([diouxXeEfFgGcs%])");

    /// <summary>
    /// Formats <paramref name="args"/> as awk's printf does; a width or precision past <paramref name="max"/> (the string
    /// limit) is refused before anything that size is made.
    /// </summary>
    public static string Sprintf(string fmt, IReadOnlyList<AV> args, long max = long.MaxValue)
    {
        int next = 0;
        AV Next() => next < args.Count ? args[next++] : AV.Uninit;
        int Size(string digits, Func<double> star)
        {
            double n = digits == "*" ? star() : digits.Length > 0 ? double.Parse(digits, CultureInfo.InvariantCulture) : 0;
            if (Math.Abs(n) > max)
            {
                throw Shell.TooLarge("awk: string", max, "build smaller strings or print as you go");
            }

            return double.IsNaN(n) ? 0 : (int)n;
        }

        return s_spec.Replace(fmt, m =>
        {
            char conv = m.Groups[4].Value[0];
            if (conv == '%')
            {
                return "%";
            }

            var flags = m.Groups[1].Value;
            int width = Size(m.Groups[2].Value, () => Next().ToNum());
            int? prec = m.Groups[3].Success ? Size(m.Groups[3].Value, () => Next().ToNum()) : null;
            if (width < 0) { flags += "-"; width = -width; }
            var arg = Next();
            string body;
            string sign = "";
            bool numeric = true;
            switch (conv)
            {
                case 'd' or 'i':
                    var n = arg.ToNum();
                    // shortcut: Out-of-range values (inf from x/0) are clamped to the long range, where mawk prints its own large numbers.
                    long l = double.IsNaN(n) ? 0 : (long)Math.Clamp(Math.Truncate(n), -9.2e18, 9.2e18);
                    sign = l < 0 ? "-" : flags.Contains('+') ? "+" : flags.Contains(' ') ? " " : "";
                    body = Math.Abs(l).ToString(CultureInfo.InvariantCulture);
                    if (prec is { } dp)
                    {
                        body = body.PadLeft(dp, '0');
                    }

                    break;
                case 'o' or 'x' or 'X' or 'u':
                    var u = (long)Math.Truncate(arg.ToNum());
                    body = conv == 'u' ? u.ToString(CultureInfo.InvariantCulture) : Convert.ToString(u, conv == 'o' ? 8 : 16);
                    if (conv == 'X')
                    {
                        body = body.ToUpperInvariant();
                    }

                    if (flags.Contains('#') && u != 0)
                    {
                        body = (conv == 'o' ? "0" : conv == 'x' ? "0x" : conv == 'X' ? "0X" : "") + body;
                    }

                    break;
                case 'e' or 'E' or 'f' or 'F' or 'g' or 'G':
                    var d = arg.ToNum();
                    sign = d < 0 || (d == 0 && double.IsNegative(d)) ? "-" : flags.Contains('+') ? "+" : flags.Contains(' ') ? " " : "";
                    d = Math.Abs(d);
                    body = conv switch
                    {
                        'e' or 'E' => E(d, prec ?? 6, conv == 'E'),
                        'f' or 'F' => d.ToString("F" + (prec ?? 6), CultureInfo.InvariantCulture),
                        _ => G(d, prec ?? 6, conv == 'G', flags.Contains('#')),
                    };
                    break;
                case 'c':
                    numeric = false;
                    body = arg.K == 0 ? ((char)(int)arg.N).ToString() : arg.ToStr() is { Length: > 0 } cs ? cs[..1] : "";
                    break;
                default: // The %s conversion.
                    numeric = false;
                    body = arg.ToStr();
                    if (prec is { } sp && sp < body.Length)
                    {
                        body = body[..sp];
                    }

                    break;
            }
            int len = sign.Length + body.Length;
            if (len >= width)
            {
                return sign + body;
            }

            if (flags.Contains('-'))
            {
                return (sign + body).PadRight(width);
            }

            if (flags.Contains('0') && numeric && !(prec != null && conv is 'd' or 'i'))
            {
                return sign + body.PadLeft(width - sign.Length, '0');
            }

            return (sign + body).PadLeft(width);
        });
    }
}

internal sealed class AwkRunner
{
    private const int MaxEvalDepth = 10_000; // Levels of an expression being evaluated.
    private int _evalDepth;

    // ---------- AST ----------
    private abstract record Node;
    private sealed record NumN(double V) : Node;
    private sealed record StrN(string V) : Node;
    private sealed record RegexN(string Pattern) : Node;
    private sealed record VarN(string Name) : Node;
    private sealed record FieldN(Node Index) : Node;
    private sealed record IndexN(string Name, List<Node> Keys) : Node;
    private sealed record AssignN(Node Target, string Op, Node Value) : Node;
    private sealed record CondN(Node C, Node A, Node B) : Node;
    private sealed record BinN(string Op, Node L, Node R) : Node;
    private sealed record UnN(string Op, Node E) : Node;
    private sealed record IncrN(Node Target, bool Inc, bool Prefix) : Node;
    private sealed record MatchN(Node S, Node Re, bool Negate) : Node;
    private sealed record InN(List<Node> Keys, string Array) : Node;
    private sealed record ConcatN(Node L, Node R) : Node;
    private sealed record CallN(string Name, List<Node> Args) : Node;
    private sealed record UserCallN(string Name, List<Node> Args) : Node;
    /// <summary>
    /// A <c>getline [var] [&lt; file]</c> expression. <c>Cmd</c> is set for <c>cmd | getline</c>.
    /// </summary>
    private sealed record GetlineN(Node? Target, Node? File, Node? Cmd) : Node;

    private abstract record Stmt;
    private sealed record BlockS(List<Stmt> Body) : Stmt;
    private sealed record ExprS(Node E) : Stmt;
    private sealed record PrintS(bool Printf, List<Node> Args, string? RedirOp, Node? Dest) : Stmt;
    private sealed record IfS(Node C, Stmt Then, Stmt? Else) : Stmt;
    private sealed record WhileS(Node C, Stmt Body, bool DoWhile) : Stmt;
    private sealed record ForS(Stmt? Init, Node? C, Stmt? Step, Stmt Body) : Stmt;
    private sealed record ForInS(string Var, string Array, Stmt Body) : Stmt;
    private sealed record SimpleS(string Kind, Node? Arg) : Stmt; // One of next, exit, break or continue.
    private sealed record DeleteS(string Array, List<Node>? Keys) : Stmt;
    private sealed record ReturnS(Node? Value) : Stmt;

    private sealed class Rule
    {
        public string Kind = "main"; // One of BEGIN, END or main.
        public Node? Pattern, Pattern2;
        public BlockS? Action;
        public bool InRange;
    }

    private sealed class NextEx : Exception;
    private sealed class ExitEx : Exception;
    private sealed class BreakEx : Exception;
    private sealed class ContinueEx : Exception;
    private sealed class ReturnEx(AV value) : Exception { public AV Value { get; } = value; }

    /// <summary>
    /// A call of a user-defined function. Its parameters are locals, and array arguments are passed by reference.
    /// </summary>
    private sealed class Frame(IEnumerable<string> parameters)
    {
        public readonly HashSet<string> Params = [.. parameters];
        public readonly Dictionary<string, AV> Scalars = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Dictionary<string, AV>> Arrays = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Pending = new(StringComparer.Ordinal); // Maps a parameter to the unset global passed for it.
    }

    private readonly CommandContext _ctx;
    private readonly Dictionary<string, AV> _vars = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, AV>> _arrays = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Regex> _regexes = new(StringComparer.Ordinal);
    private readonly List<(string Path, bool Append, StringBuilder Text)> _outputs = [];
    private readonly Random _random = new(0);
    private List<string> _fields = [""];
    private int _exitCode;
    private long _iterations;
    private Dictionary<string, (List<string> Params, BlockS Body)> _functions = [];
    private readonly List<Frame> _frames = [];
    private IEnumerator<string> _input = Enumerable.Empty<string>().GetEnumerator(); // The main input's records, shared by the rules and getline.
    private readonly Dictionary<string, IEnumerator<string>> _getlineFiles = new(StringComparer.Ordinal);

    public AwkRunner(CommandContext ctx) => this._ctx = ctx;

    private AwkError Err(string msg) => new(msg);
    private sealed class AwkError(string message) : ShellException(message, 2);

    // ---------- driver ----------

    public async Task<int> RunAsync()
    {
        var args = this._ctx.Args;
        string? program = null;
        var assigns = new List<string>();
        var operands = new List<string>();
        string? fs = null;
        int i = 0;
        for (; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--") { i++; break; }
            if (a == "--version" || (a == "-W" && i + 1 < args.Count && args[i + 1] == "version"))
            {
                this._ctx.Stdout.WriteLine(CommandSpec.Of("awk").Version);
                return 0;
            }
            if (a.Length < 2 || a[0] != '-')
            {
                break;
            }

            string Val(string flag) => a.Length > 2 ? a[2..] : ++i < args.Count ? args[i] : throw this.Err($"option requires an argument -- {flag}");
            if (a.StartsWith("-F"))
            {
                fs = Val("F");
            }
            else if (a.StartsWith("-v"))
            {
                assigns.Add(Val("v"));
            }
            else if (a.StartsWith("-f")) { var source = Val("f"); program = source is "-" or "/dev/stdin" ? this._ctx.StdinText : this._ctx.Fs.ReadAllText(this._ctx.ResolvePath(source)); }
            else
            {
                throw this.Err($"unknown option {a}");
            }
        }
        if (program == null)
        {
            if (i >= args.Count)
            {
                throw this.Err("usage: awk [-F fs][-v var=value][prog | -f progfile][file ...]");
            }

            program = args[i++];
        }
        operands.AddRange(args.Skip(i));

        var parser = new AwkParser(program);
        var rules = parser.Parse();
        this._functions = parser.Functions;
        this.SetVar("FS", AV.Str(fs == null ? " " : fs == "t" ? "\t" : Builtins.Unescape(fs)));
        this.SetVar("OFS", AV.Str(" "));
        this.SetVar("ORS", AV.Str("\n"));
        this.SetVar("RS", AV.Str("\n"));
        this.SetVar("SUBSEP", AV.Str("\u001c"));
        this.SetVar("CONVFMT", AV.Str("%.6g"));
        this.SetVar("OFMT", AV.Str("%.6g"));
        this.SetVar("NR", AV.Num(0));
        this.SetVar("FNR", AV.Num(0));
        this.SetVar("RSTART", AV.Num(0));
        this.SetVar("RLENGTH", AV.Num(-1));
        this.SetVar("FILENAME", AV.Str(""));
        var environ = this._arrays["ENVIRON"] = new(StringComparer.Ordinal);
        foreach (var (k, v) in this._ctx.Shell.Environment)
        {
            environ[k] = AV.StrNum(v);
        }

        foreach (var a in assigns)
        {
            this.Assign(a);
        }

        this._input = this.InputRecords(operands).GetEnumerator();
        using var dropped = this._ctx.Shell.WhenDropped(this.WriteFiles); // Left waiting in a pipeline when the call stops.
        try
        {
            foreach (var r in rules.Where(r => r.Kind == "BEGIN"))
            {
                this.Exec(r.Action!);
            }

            if (rules.Any(r => r.Kind != "BEGIN"))
            {
                await this.ProcessInputAsync(rules).ConfigureAwait(false);
            }
        }
        catch (ExitEx) { }
        try
        {
            foreach (var r in rules.Where(r => r.Kind == "END"))
            {
                this.Exec(r.Action!);
            }
        }
        catch (ExitEx) { }

        dropped?.Dispose();
        this.WriteFiles();
        return this._exitCode;
    }

    // Writes what print > "file" and print >> "file" collected.
    private void WriteFiles()
    {
        foreach (var (path, append, text) in this._outputs)
        {
            if (append)
            {
                this._ctx.Fs.AppendAllText(path, text.ToString());
            }
            else
            {
                this._ctx.Fs.WriteAllText(path, text.ToString());
            }
        }
    }

    private bool Assign(string assignment)
    {
        var m = Regex.Match(assignment, @"^([A-Za-z_][A-Za-z0-9_]*)=(.*)$", RegexOptions.Singleline);
        if (!m.Success)
        {
            return false;
        }

        this.SetVar(m.Groups[1].Value, AV.StrNum(Builtins.Unescape(m.Groups[2].Value)));
        return true;
    }

    /// <summary>
    /// Gets the main input: the records of each file operand in turn, or of standard input when there are none. A
    /// <c>var=value</c> operand is applied when it is reached.
    /// </summary>
    private IEnumerable<string> InputRecords(List<string> operands)
    {
        bool readAny = false;
        foreach (var op in operands)
        {
            if (this.Assign(op))
            {
                continue;
            }

            readAny = true;
            string name, text;
            if (op == "-")
            {
                this._vars["FILENAME"] = AV.Str("");
                this._vars["FNR"] = AV.Num(0);
                foreach (var r in this.StdinRecords())
                {
                    yield return r;
                }

                continue;
            }
            else
            {
                var path = this._ctx.ResolvePath(op);
                if (!this._ctx.Fs.IsFile(path))
                {
                    this._ctx.Stderr.WriteLine($"awk: cannot open \"{op}\" ({(this._ctx.Fs.IsDirectory(path) ? "Is a directory" : "No such file or directory")})");
                    this._exitCode = 2;
                    continue;
                }
                (name, text) = (op, this._ctx.Fs.ReadAllText(path));
            }
            this._vars["FILENAME"] = AV.Str(name);
            this._vars["FNR"] = AV.Num(0);
            foreach (var r in this.Records(text))
            {
                yield return r;
            }
        }
        if (!readAny)
        {
            this._vars["FILENAME"] = AV.Str("");
            foreach (var r in this.StdinRecords())
            {
                yield return r;
            }
        }
    }

    /// <summary>
    /// Gets standard input's records. One per line is read as it arrives, so a program that exits early (<c>NR == 1 { print;
    /// exit }</c>) ends a pipeline's writer as in bash.
    /// </summary>
    private IEnumerable<string> StdinRecords()
    {
        if (this._vars["RS"].ToStr() != "\n")
        {
            foreach (var r in this.Records(this._ctx.StdinText))
            {
                yield return r;
            }

            yield break;
        }

        while (this._ctx.StdinBuffer.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private async Task ProcessInputAsync(List<Rule> rules)
    {
        var main = rules.Where(r => r.Kind == "main").ToList();
        while (this._input.MoveNext())
        {
            await Shell.YieldAsync(this._ctx.Stdout).ConfigureAwait(false); // What it printed so far goes to a pipe's reader first.
            this._ctx.Step(); // Slow patterns over many records stop at the call's time limit.
            this._vars["NR"] = AV.Num(this._vars["NR"].ToNum() + 1);
            this._vars["FNR"] = AV.Num(this._vars["FNR"].ToNum() + 1);
            this.SetRecord(this._input.Current);
            try
            {
                foreach (var r in main)
                {
                    if (this.Matches(r))
                    {
                        if (r.Action != null)
                        {
                            this.Exec(r.Action);
                        }
                        else
                        {
                            this.Print(new PrintS(false, [], null, null));
                        }
                    }
                }
            }
            catch (NextEx) { }
        }
    }

    /// <summary>
    /// Splits input into records on <c>RS</c>: a newline, one character, a regular expression, or "" for paragraphs separated by
    /// blank lines.
    /// </summary>
    private List<string> Records(string text)
    {
        var rs = this._vars["RS"].ToStr();
        if (rs == "\n")
        {
            return Builtins.SplitLines(text);
        }

        if (rs.Length == 0)
        {
            return Regex.Split(text.Trim('\n'), @"\n\n+").Where(p => p.Length > 0).ToList();
        }

        var parts = rs.Length == 1 ? text.Split(rs[0]).ToList() : this.GetRegex(rs).Split(text).ToList();
        if (parts.Count > 0 && parts[^1].Length == 0)
        {
            parts.RemoveAt(parts.Count - 1);
        }

        return parts;
    }

    private bool Matches(Rule r)
    {
        if (r.Pattern == null)
        {
            return true;
        }

        if (r.Pattern2 == null)
        {
            return this.Eval(r.Pattern).Truthy;
        }

        if (r.InRange)
        {
            if (this.Eval(r.Pattern2).Truthy)
            {
                r.InRange = false;
            }

            return true;
        }
        if (!this.Eval(r.Pattern).Truthy)
        {
            return false;
        }

        r.InRange = !this.Eval(r.Pattern2).Truthy;
        return true;
    }

    // ---------- variables & fields ----------

    /// <summary>
    /// Gets the current function frame when <paramref name="name"/> is one of its parameters, or <see langword="null"/> otherwise.
    /// </summary>
    private Frame? Local(string name) => this._frames.Count > 0 && this._frames[^1].Params.Contains(name) ? this._frames[^1] : null;

    private bool IsArray(string name) => this.Local(name) is { } f ? f.Arrays.ContainsKey(name) : this._arrays.ContainsKey(name);

    private AV GetVar(string name)
    {
        if (this.Local(name) is { } f)
        {
            if (f.Arrays.ContainsKey(name))
            {
                throw this.Err($"attempt to use array {name} in a scalar context");
            }

            return f.Scalars.GetValueOrDefault(name, AV.Uninit);
        }
        return name == "NF" ? AV.Num(this._fields.Count - 1) : this._vars.GetValueOrDefault(name, AV.Uninit);
    }

    private void SetVar(string name, AV v)
    {
        if (this.Local(name) is { } f)
        {
            if (f.Arrays.ContainsKey(name))
            {
                throw this.Err($"can't assign to {name}; it's an array name.");
            }

            f.Scalars[name] = v;
            return;
        }
        if (name == "NF")
        {
            int n = Math.Max(0, (int)v.ToNum());
            while (this._fields.Count - 1 < n)
            {
                this._fields.Add("");
            }

            if (this._fields.Count - 1 > n)
            {
                this._fields.RemoveRange(n + 1, this._fields.Count - 1 - n);
            }

            this.Rebuild();
            return;
        }
        if (this._arrays.ContainsKey(name))
        {
            throw this.Err($"can't assign to {name}; it's an array name.");
        }

        this._vars[name] = v;
    }

    private void SetRecord(string line)
    {
        var fs = this._vars["FS"].ToStr();
        if (this._vars["RS"].ToStr().Length == 0 && fs != " ") // In paragraph mode a newline always separates fields too.
        {
            fs = fs.Length == 0 ? "\n" : $"(?:{(fs.Length > 1 ? fs : Regex.Escape(fs))})|\n";
        }

        this._fields = [line];
        this._fields.AddRange(this.SplitFields(line, fs));
    }

    /// <summary>
    /// Converts a value to a string, formatting a number with <c>CONVFMT</c>. Integers stay integers.
    /// </summary>
    private string Str(AV v) => v.K == 0 ? AwkFormat.Number(v.N, this._vars["CONVFMT"].ToStr() is { Length: > 0 } f ? f : null, this._ctx.Budget.MaxBytes) : v.ToStr();

    private List<string> SplitFields(string s, string fs)
    {
        if (s.Length == 0)
        {
            return [];
        }

        if (fs == " ")
        {
            return s.Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        if (fs.Length == 1 && fs != "\\")
        {
            return s.Split(fs[0]).ToList();
        }

        if (fs.Length == 0)
        {
            return s.Select(c => c.ToString()).ToList();
        }

        return this.GetRegex(fs).Split(s).ToList();
    }

    private void Rebuild() => this._fields[0] = string.Join(this.GetVar("OFS").ToStr(), this._fields.Skip(1));

    private string GetField(int i)
    {
        if (i < 0)
        {
            throw this.Err($"trying to access out of range field {i}");
        }

        return i < this._fields.Count ? this._fields[i] : "";
    }

    private void SetField(int i, string v)
    {
        if (i < 0)
        {
            throw this.Err($"trying to access out of range field {i}");
        }

        if (i == 0) { this.SetRecord(v); return; }
        while (this._fields.Count <= i)
        {
            this._fields.Add("");
        }

        this._fields[i] = v;
        this.Rebuild();
    }

    private Dictionary<string, AV> Array(string name)
    {
        if (this.Local(name) is { } f)
        {
            if (f.Scalars.TryGetValue(name, out var sv) && sv.K != 3)
            {
                throw this.Err($"can't use scalar {name} as array");
            }

            if (f.Pending.Remove(name, out var global))
            {
                if (!this._arrays.TryGetValue(global, out var shared))
                {
                    this._arrays[global] = shared = new(StringComparer.Ordinal);
                }

                f.Arrays[name] = shared;
            }
            if (!f.Arrays.TryGetValue(name, out var local))
            {
                f.Arrays[name] = local = new(StringComparer.Ordinal);
            }

            return local;
        }
        if (this._vars.ContainsKey(name) && this._vars[name].K != 3)
        {
            throw this.Err($"can't use scalar {name} as array");
        }

        if (!this._arrays.TryGetValue(name, out var arr))
        {
            this._arrays[name] = arr = new(StringComparer.Ordinal);
        }

        return arr;
    }

    private string Key(List<Node> keys) => string.Join(this.GetVar("SUBSEP").ToStr(), keys.Select(k => this.Str(this.Eval(k))));

    private Regex GetRegex(string pattern)
    {
        if (this._regexes.TryGetValue(pattern, out var re))
        {
            return re;
        }

        try { re = new Regex(Builtins.PosixToNet(pattern, extended: true, bracketEscapes: true), RegexOptions.CultureInvariant, Shell.RegexTimeout); }
        catch (ArgumentException e) { throw this.Err($"invalid regular expression /{pattern}/: {e.Message}"); }
        return this._regexes[pattern] = re;
    }

    private Regex RegexOf(Node n) => this.GetRegex(n is RegexN r ? r.Pattern : this.Eval(n).ToStr());

    private AV Get(Node lv) => lv switch
    {
        VarN v => this.GetVar(v.Name),
        FieldN f => AV.StrNum(this.GetField((int)this.Eval(f.Index).ToNum())),
        IndexN ix => this.Array(ix.Name) is var arr && this.Key(ix.Keys) is var k && arr.TryGetValue(k, out var val) ? val : arr[k] = AV.Uninit,
        _ => throw this.Err("invalid assignment target"),
    };

    private void Set(Node lv, AV v)
    {
        switch (lv)
        {
            case VarN var: this.SetVar(var.Name, v); break;
            case FieldN f: this.SetField((int)this.Eval(f.Index).ToNum(), v.ToStr()); break;
            case IndexN ix: this.Array(ix.Name)[this.Key(ix.Keys)] = v; break;
            default: throw this.Err("invalid assignment target");
        }
    }

    // ---------- statements ----------

    private void Exec(Stmt s)
    {
        Shell.CheckStack();
        switch (s)
        {
            case BlockS b: foreach (var x in b.Body) { this.Exec(x); } break;
            case ExprS e: this.Eval(e.E); break;
            case PrintS p: this.Print(p); break;
            case IfS i:
                if (this.Eval(i.C).Truthy)
                {
                    this.Exec(i.Then);
                }
                else if (i.Else != null)
                {
                    this.Exec(i.Else);
                }

                break;
            case WhileS w:
                if (w.DoWhile) { do { if (!this.Loop(w.Body)) { break; } } while (this.Eval(w.C).Truthy); }
                else
                {
                    while (this.Eval(w.C).Truthy)
                    {
                        if (!this.Loop(w.Body))
                        {
                            break;
                        }
                    }
                }

                break;
            case ForS f:
                if (f.Init != null)
                {
                    this.Exec(f.Init);
                }

                while (f.C == null || this.Eval(f.C).Truthy)
                {
                    if (!this.Loop(f.Body))
                    {
                        break;
                    }

                    if (f.Step != null)
                    {
                        this.Exec(f.Step);
                    }
                }
                break;
            case ForInS fi:
                foreach (var k in this.Array(fi.Array).Keys.ToList())
                {
                    this.SetVar(fi.Var, AV.StrNum(k));
                    if (!this.Loop(fi.Body))
                    {
                        break;
                    }
                }
                break;
            case SimpleS { Kind: "next" }: throw new NextEx();
            case SimpleS { Kind: "exit" } ex:
                if (ex.Arg != null)
                {
                    this._exitCode = (int)this.Eval(ex.Arg).ToNum();
                }

                throw new ExitEx();
            case SimpleS { Kind: "break" }: throw new BreakEx();
            case SimpleS { Kind: "continue" }: throw new ContinueEx();
            case ReturnS r:
                if (this._frames.Count == 0)
                {
                    throw this.Err("return outside function");
                }

                throw new ReturnEx(r.Value == null ? AV.Uninit : this.Eval(r.Value));
            case DeleteS d:
                if (d.Keys == null)
                {
                    this.Array(d.Array).Clear();
                }
                else
                {
                    this.Array(d.Array).Remove(this.Key(d.Keys));
                }

                break;
        }
    }

    private LimitExceeded TooLarge() => Shell.TooLarge("awk: string", this._ctx.Budget.MaxBytes, "build smaller strings or print as you go");

    /// <summary>
    /// Runs a loop body.
    /// </summary>
    /// <returns><see langword="false"/> when the body ran <c>break</c>.</returns>
    private bool Loop(Stmt body)
    {
        if (++this._iterations > 10_000_000)
        {
            throw this.Err("loop iteration limit exceeded");
        }

        this._ctx.Step();
        try { this.Exec(body); return true; }
        catch (BreakEx) { return false; }
        catch (ContinueEx) { return true; }
    }

    private string OutputString(AV v) => v.K == 0 ? AwkFormat.Number(v.N, this.GetVar("OFMT").ToStr(), this._ctx.Budget.MaxBytes) : v.ToStr();

    private void Print(PrintS p)
    {
        string text;
        if (p.Printf)
        {
            if (p.Args.Count == 0)
            {
                throw this.Err("printf: no format");
            }

            text = AwkFormat.Sprintf(this.Eval(p.Args[0]).ToStr(), p.Args.Skip(1).Select(this.Eval).ToList(), this._ctx.Budget.MaxBytes);
        }
        else
        {
            text = (p.Args.Count == 0 ? this._fields[0] : string.Join(this.GetVar("OFS").ToStr(), p.Args.Select(a => this.OutputString(this.Eval(a)))))
                   + this.GetVar("ORS").ToStr();
        }
        if (p.Dest == null) { this._ctx.Stdout.Write(text); return; }
        var dest = this.Eval(p.Dest).ToStr();
        if (dest is "/dev/stdout" or "-") { this._ctx.Stdout.Write(text); return; }
        if (dest == "/dev/stderr") { this._ctx.Stderr.Write(text); return; }
        var path = this._ctx.ResolvePath(dest);
        var existing = this._outputs.FindIndex(o => o.Path == path);
        if (existing < 0) { this._outputs.Add((path, p.RedirOp == ">>", new StringBuilder())); existing = this._outputs.Count - 1; }
        this._outputs[existing].Text.Append(text);
    }

    // ---------- expressions ----------

    private static int Compare(AV a, AV b) =>
        a.IsNumeric && b.IsNumeric ? a.ToNum().CompareTo(b.ToNum()) : string.CompareOrdinal(a.ToStr(), b.ToStr());

    private AV Eval(Node n)
    {
        // A counted cap as well as the stack check: a long left-deep chain (1+1+…) uses small frames, so the stack check
        // alone ends it on a small stack and lets it through on a big one, and the result would depend on the thread.
        this._evalDepth++;
        try
        {
            if (this._evalDepth > MaxEvalDepth)
            {
                throw new LimitExceeded("maximum nesting level exceeded", "nesting");
            }

            return this.EvalNode(n);
        }
        finally
        {
            this._evalDepth--;
        }
    }

    private AV EvalNode(Node n)
    {
        Shell.CheckStack();
        switch (n)
        {
            case NumN x: return AV.Num(x.V);
            case StrN s: return AV.Str(s.V);
            case RegexN r: return AV.Bool(this.GetRegex(r.Pattern).IsMatch(this._fields[0]));
            case VarN or FieldN or IndexN: return this.Get(n);
            case AssignN a:
            {
                var v = this.Eval(a.Value);
                if (a.Op != "=")
                {
                    double l = this.Get(a.Target).ToNum(), r = v.ToNum();
                    v = AV.Num(this.Arith(a.Op[..^1], l, r));
                }
                this.Set(a.Target, v);
                return v;
            }
            case CondN c: return this.Eval(c.C).Truthy ? this.Eval(c.A) : this.Eval(c.B);
            case BinN { Op: "&&" } b: return AV.Bool(this.Eval(b.L).Truthy && this.Eval(b.R).Truthy);
            case BinN { Op: "||" } b: return AV.Bool(this.Eval(b.L).Truthy || this.Eval(b.R).Truthy);
            case BinN b:
            {
                var l = this.Eval(b.L);
                var r = this.Eval(b.R);
                return b.Op switch
                {
                    "<" => AV.Bool(Compare(l, r) < 0),
                    "<=" => AV.Bool(Compare(l, r) <= 0),
                    ">" => AV.Bool(Compare(l, r) > 0),
                    ">=" => AV.Bool(Compare(l, r) >= 0),
                    "==" => AV.Bool(Compare(l, r) == 0),
                    "!=" => AV.Bool(Compare(l, r) != 0),
                    _ => AV.Num(this.Arith(b.Op, l.ToNum(), r.ToNum())),
                };
            }
            case UnN u:
                var e = this.Eval(u.E);
                return u.Op switch { "!" => AV.Bool(!e.Truthy), "-" => AV.Num(-e.ToNum()), _ => AV.Num(e.ToNum()) };
            case IncrN inc:
            {
                var old = this.Get(inc.Target).ToNum();
                var nv = old + (inc.Inc ? 1 : -1);
                this.Set(inc.Target, AV.Num(nv));
                return AV.Num(inc.Prefix ? nv : old);
            }
            case MatchN m: return AV.Bool(this.RegexOf(m.Re).IsMatch(this.Eval(m.S).ToStr()) != m.Negate);
            case InN i: return AV.Bool(this.Array(i.Array).ContainsKey(this.Key(i.Keys)));
            case ConcatN c:
            {
                var (l, r) = (this.Str(this.Eval(c.L)), this.Str(this.Eval(c.R)));
                if (l.Length + (long)r.Length > this._ctx.Budget.MaxBytes)
                {
                    throw this.TooLarge();
                }

                return AV.Str(l + r);
            }
            case CallN call: return this.Call(call);
            case UserCallN u: return this.UserCall(u);
            case GetlineN g: return this.Getline(g);
        }
        throw this.Err("unsupported expression");
    }

    private double Arith(string op, double l, double r) => op switch
    {
        "+" => l + r,
        "-" => l - r,
        "*" => l * r,
        "/" => l / r, // mawk (Ubuntu's awk) gives IEEE results, inf or -nan, rather than an error.
        "%" => r == 0 ? double.NaN : l % r,
        "^" or "**" => Math.Pow(l, r),
        _ => throw this.Err($"unknown operator {op}"),
    };

    private AV Call(CallN c)
    {
        var a = c.Args;
        string S(int i) => i < a.Count ? this.Str(this.Eval(a[i])) : "";
        double N(int i) => i < a.Count ? this.Eval(a[i]).ToNum() : 0;
        switch (c.Name)
        {
            case "length":
                if (a.Count == 0)
                {
                    return AV.Num(this._fields[0].Length);
                }

                if (a[0] is VarN v && this.IsArray(v.Name))
                {
                    return AV.Num(this.Array(v.Name).Count);
                }

                return AV.Num(S(0).Length);
            case "substr":
            {
                var s = S(0);
                double m = Math.Round(N(1), MidpointRounding.ToEven);
                double end = a.Count > 2 ? m + Math.Round(N(2), MidpointRounding.ToEven) : double.PositiveInfinity;
                double start = Math.Max(m, 1);
                end = Math.Min(end, s.Length + 1);
                return AV.Str(end <= start ? "" : s[((int)start - 1)..((int)end - 1)]);
            }
            case "index": return AV.Num(S(0).IndexOf(S(1), StringComparison.Ordinal) + 1);
            case "split":
            {
                if (a.Count < 2 || a[1] is not VarN target)
                {
                    throw this.Err("split: second argument must be an array name");
                }

                var parts = a.Count > 2 ? (a[2] is RegexN re ? this.GetRegex(re.Pattern).Split(S(0)).ToList() : this.SplitFields(S(0), S(2))) : this.SplitFields(S(0), this.GetVar("FS").ToStr());
                if (S(0).Length == 0)
                {
                    parts = [];
                }

                var dest = this.Array(target.Name);
                dest.Clear();
                for (int i = 0; i < parts.Count; i++)
                {
                    dest[(i + 1).ToString(CultureInfo.InvariantCulture)] = AV.StrNum(parts[i]);
                }

                return AV.Num(parts.Count);
            }
            case "sub" or "gsub":
            {
                if (a.Count < 2)
                {
                    throw this.Err($"{c.Name}: requires at least 2 arguments");
                }

                var re = this.RegexOf(a[0]);
                var repl = S(1);
                var target = a.Count > 2 ? a[2] : new FieldN(new NumN(0));
                var src = this.Get(target).ToStr();
                int count = 0, pos = 0;
                // Use one builder rather than Regex.Replace, which holds a string per match until the end.
                var sb = new StringBuilder();
                for (var m = re.Match(src); m.Success; m = m.NextMatch())
                {
                    count++;
                    sb.Append(src, pos, m.Index - pos);
                    for (int i = 0; i < repl.Length; i++)
                    {
                        if (repl[i] == '\\' && i + 1 < repl.Length && repl[i + 1] is '&' or '\\')
                        {
                            sb.Append(repl[++i]);
                        }
                        else if (repl[i] == '&')
                        {
                            sb.Append(src, m.Index, m.Length);
                        }
                        else
                        {
                            sb.Append(repl[i]);
                        }
                    }
                    pos = m.Index + m.Length;
                    if (sb.Length > this._ctx.Budget.MaxBytes)
                    {
                        throw this.TooLarge();
                    }

                    if (c.Name == "sub")
                    {
                        break;
                    }
                }
                if (count > 0)
                {
                    this.Set(target, AV.Str(sb.Append(src, pos, src.Length - pos).ToString()));
                }

                return AV.Num(count);
            }
            case "match":
            {
                var m = this.RegexOf(a[1]).Match(S(0));
                this.SetVar("RSTART", AV.Num(m.Success ? m.Index + 1 : 0));
                this.SetVar("RLENGTH", AV.Num(m.Success ? m.Length : -1));
                return AV.Num(m.Success ? m.Index + 1 : 0);
            }
            case "sprintf": return AV.Str(AwkFormat.Sprintf(S(0), a.Skip(1).Select(this.Eval).ToList(), this._ctx.Budget.MaxBytes));
            case "tolower": return AV.Str(S(0).ToLowerInvariant());
            case "toupper": return AV.Str(S(0).ToUpperInvariant());
            case "int": return AV.Num(Math.Truncate(N(0)));
            case "sqrt": return AV.Num(Math.Sqrt(N(0)));
            case "exp": return AV.Num(Math.Exp(N(0)));
            case "log": return AV.Num(Math.Log(N(0)));
            case "sin": return AV.Num(Math.Sin(N(0)));
            case "cos": return AV.Num(Math.Cos(N(0)));
            case "atan2": return AV.Num(Math.Atan2(N(0), N(1)));
            case "rand": return AV.Num(this._random.NextDouble());
            case "srand": return AV.Num(0);
            case "fflush": return AV.Num(0);
            case "close":
            {
                var name = S(0);
                return AV.Num(this._getlineFiles.Remove(this._ctx.ResolvePath(name)) || this._outputs.Any(o => o.Path == this._ctx.ResolvePath(name)) ? 0 : -1);
            }
            case "system": throw this.Err("system() is not supported");
        }
        throw this.Err($"calling undefined function {c.Name}");
    }

    private AV UserCall(UserCallN c)
    {
        if (!this._functions.TryGetValue(c.Name, out var fn))
        {
            throw this.Err($"function `{c.Name}' not defined");
        }

        if (c.Args.Count > fn.Params.Count)
        {
            throw this.Err($"function `{c.Name}' called with more arguments than declared");
        }

        if (this._frames.Count >= 200)
        {
            throw this.Err($"function `{c.Name}': call nesting too deep");
        }

        var frame = new Frame(fn.Params);
        for (int i = 0; i < c.Args.Count; i++)
        {
            var (param, arg) = (fn.Params[i], c.Args[i]);
            if (arg is VarN v && this.IsArray(v.Name))
            {
                frame.Arrays[param] = this.Array(v.Name); // Arrays are passed by reference.
            }
            else if (arg is VarN g && this.Local(g.Name) == null && !this._vars.ContainsKey(g.Name) && g.Name != "NF")
            {
                frame.Pending[param] = g.Name; // This may become a global array.
            }
            else
            {
                frame.Scalars[param] = this.Eval(arg);
            }
        }
        this._frames.Add(frame);
        try
        {
            this.Exec(fn.Body);
            return AV.Uninit;
        }
        catch (ReturnEx r) { return r.Value; }
        finally { this._frames.RemoveAt(this._frames.Count - 1); }
    }

    private AV Getline(GetlineN g)
    {
        if (g.Cmd != null)
        {
            throw this.Err("\"command\" | getline is not supported");
        }

        string record;
        if (g.File != null)
        {
            var name = this.Eval(g.File).ToStr();
            var key = name is "-" or "/dev/stdin" ? "-" : this._ctx.ResolvePath(name);
            if (!this._getlineFiles.TryGetValue(key, out var it))
            {
                if (key != "-" && !this._ctx.Fs.IsFile(key))
                {
                    return AV.Num(-1);
                }

                this._getlineFiles[key] = it = this.Records(key == "-" ? this._ctx.StdinText : this._ctx.Fs.ReadAllText(key)).GetEnumerator();
            }
            if (!it.MoveNext())
            {
                return AV.Num(0);
            }

            record = it.Current;
        }
        else
        {
            if (!this._input.MoveNext())
            {
                return AV.Num(0);
            }

            record = this._input.Current;
            this._vars["NR"] = AV.Num(this._vars["NR"].ToNum() + 1);
            this._vars["FNR"] = AV.Num(this._vars["FNR"].ToNum() + 1);
        }
        if (g.Target == null)
        {
            this.SetRecord(record);
        }
        else
        {
            this.Set(g.Target, AV.StrNum(record));
        }

        return AV.Num(1);
    }

    // ---------- parser ----------

    private enum TK { Num, Str, Regex, Name, Func, Call, Keyword, Op, Newline, EOF }
    private readonly record struct Tok(TK Kind, string Text, double Num = 0);

    private sealed class AwkParser
    {
        private static readonly HashSet<string> s_keywords = ["BEGIN", "END", "if", "else", "while", "for", "do", "break", "continue", "next", "nextfile", "exit", "delete", "in", "print", "printf", "getline", "function", "func", "return"];
        private static readonly HashSet<string> s_funcs = ["length", "substr", "index", "split", "sub", "gsub", "match", "sprintf", "tolower", "toupper", "int", "sqrt", "exp", "log", "sin", "cos", "atan2", "rand", "srand", "system", "close", "fflush"];
        private static readonly string[] s_ops = ["**=", "+=", "-=", "*=", "/=", "%=", "^=", "**", "==", "<=", ">=", "!=", "++", "--", "&&", "||", ">>", "!~", "{", "}", "(", ")", "[", "]", ";", ",", "+", "-", "*", "/", "%", "^", "!", ">", "<", "|", "?", ":", "~", "$", "="];
        private static readonly HashSet<string> s_assignOps = ["=", "+=", "-=", "*=", "/=", "%=", "^=", "**="];

        private readonly List<Tok> _t;
        private int _p;
        public readonly Dictionary<string, (List<string> Params, BlockS Body)> Functions = new(StringComparer.Ordinal);

        public AwkParser(string src) => this._t = Lex(src);

        private static AwkError Err(string m) => new($"syntax error: {m}");

        private static List<Tok> Lex(string s)
        {
            var toks = new List<Tok>();
            bool RegexAllowed() => toks.Count == 0 || toks[^1] switch
            {
                { Kind: TK.Num or TK.Str or TK.Name or TK.Regex } => false,
                { Kind: TK.Func, Text: "length" } => false,
                { Kind: TK.Op, Text: ")" or "]" or "$" or "++" or "--" } => false,
                _ => true,
            };
            for (int i = 0; i < s.Length;)
            {
                char c = s[i];
                if (c is ' ' or '\t' or '\r') { i++; continue; }
                if (c == '\\' && i + 1 < s.Length && s[i + 1] == '\n') { i += 2; continue; }
                if (c == '#') { while (i < s.Length && s[i] != '\n') { i++; } continue; }
                if (c == '\n') { toks.Add(new(TK.Newline, "\n")); i++; continue; }
                if (char.IsDigit(c) || (c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
                {
                    var m = Regex.Match(s[i..], @"^(0[xX][0-9a-fA-F]+|\d*\.?\d*([eE][-+]?\d+)?)");
                    var txt = m.Value;
                    double v = txt.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(txt[2..], 16) : double.Parse(txt, NumberStyles.Float, CultureInfo.InvariantCulture);
                    toks.Add(new(TK.Num, txt, v));
                    i += txt.Length;
                    continue;
                }
                if (c == '"')
                {
                    var sb = new StringBuilder();
                    for (i++; i < s.Length && s[i] != '"'; i++)
                    {
                        if (s[i] == '\\' && i + 1 < s.Length)
                        {
                            char n = s[++i];
                            sb.Append(n switch { 'n' => "\n", 't' => "\t", 'r' => "\r", '\\' => "\\", '"' => "\"", '/' => "/", 'a' => "\a", 'b' => "\b", 'f' => "\f", 'v' => "\v", _ => "\\" + n });
                        }
                        else
                        {
                            sb.Append(s[i]);
                        }
                    }
                    if (i >= s.Length)
                    {
                        throw Err("non-terminated string");
                    }

                    i++;
                    toks.Add(new(TK.Str, sb.ToString()));
                    continue;
                }
                if (c == '/' && RegexAllowed())
                {
                    var sb = new StringBuilder();
                    bool inClass = false;
                    for (i++; i < s.Length && (s[i] != '/' || inClass); i++)
                    {
                        if (s[i] == '\n')
                        {
                            throw Err("newline in regex");
                        }

                        if (s[i] == '\\' && i + 1 < s.Length)
                        {
                            if (s[i + 1] == '/')
                            {
                                sb.Append('/');
                            }
                            else
                            {
                                sb.Append(s[i]).Append(s[i + 1]);
                            }

                            i++;
                            continue;
                        }
                        if (s[i] == '[')
                        {
                            inClass = true;
                        }
                        else if (s[i] == ']')
                        {
                            inClass = false;
                        }

                        sb.Append(s[i]);
                    }
                    if (i >= s.Length)
                    {
                        throw Err("non-terminated regular expression");
                    }

                    i++;
                    toks.Add(new(TK.Regex, sb.ToString()));
                    continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    int j = i;
                    while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_'))
                    {
                        j++;
                    }

                    var w = s[i..j];
                    var kind = s_keywords.Contains(w) ? TK.Keyword : s_funcs.Contains(w) ? TK.Func : TK.Name;
                    if (kind == TK.Name && j < s.Length && s[j] == '(')
                    {
                        kind = TK.Call; // A user-defined function call allows no space before the (.
                    }

                    toks.Add(new(kind, w));
                    i = j;
                    continue;
                }
                var op = s_ops.FirstOrDefault(o => string.CompareOrdinal(s, i, o, 0, o.Length) == 0) ?? throw Err($"unexpected character '{c}'");
                toks.Add(new(TK.Op, op));
                i += op.Length;
            }
            toks.Add(new(TK.EOF, ""));
            return toks;
        }

        private Tok Peek => this._t[this._p];
        private Tok PeekAt(int o) => this._t[Math.Min(this._p + o, this._t.Count - 1)];
        private bool IsOp(string o) => this.Peek.Kind == TK.Op && this.Peek.Text == o;
        private bool IsKw(string k) => this.Peek.Kind == TK.Keyword && this.Peek.Text == k;
        private bool Accept(string o) { if (!this.IsOp(o)) { return false; } this._p++; return true; }
        private void Expect(string o)
        {
            if (!this.Accept(o))
            {
                throw Err($"expected '{o}' near '{this.Peek.Text}'");
            }
        }
        private void SkipNewlines()
        {
            while (this.Peek.Kind == TK.Newline)
            {
                this._p++;
            }
        }
        private void SkipTerminators()
        {
            while (this.Peek.Kind == TK.Newline || this.IsOp(";"))
            {
                this._p++;
            }
        }

        public List<Rule> Parse()
        {
            var rules = new List<Rule>();
            this.SkipTerminators();
            while (this.Peek.Kind != TK.EOF)
            {
                var r = new Rule();
                if (this.IsKw("BEGIN") || this.IsKw("END")) { r.Kind = this.Peek.Text; this._p++; this.SkipNewlines(); r.Action = this.Block(); }
                else if (this.IsKw("function") || this.IsKw("func"))
                {
                    this._p++;
                    var name = this.Peek.Kind is TK.Name or TK.Call ? this.Peek.Text : throw Err("function name expected");
                    this._p++;
                    this.Expect("(");
                    var parameters = new List<string>();
                    while (!this.IsOp(")"))
                    {
                        parameters.Add(this.Peek.Kind == TK.Name ? this.Peek.Text : throw Err("function parameter name expected"));
                        this._p++;
                        if (!this.Accept(","))
                        {
                            break;
                        }

                        this.SkipNewlines();
                    }
                    this.Expect(")");
                    this.SkipNewlines();
                    this.Functions[name] = (parameters, this.Block());
                    this.SkipTerminators();
                    continue;
                }
                else
                {
                    if (!this.IsOp("{"))
                    {
                        r.Pattern = this.Expr(false);
                        if (this.Accept(",")) { this.SkipNewlines(); r.Pattern2 = this.Expr(false); }
                    }
                    if (this.IsOp("{"))
                    {
                        r.Action = this.Block();
                    }
                }
                rules.Add(r);
                this.SkipTerminators();
            }
            return rules;
        }

        private BlockS Block()
        {
            this.Expect("{");
            var body = new List<Stmt>();
            while (true)
            {
                this.SkipTerminators();
                if (this.Accept("}"))
                {
                    break;
                }

                if (this.Peek.Kind == TK.EOF)
                {
                    throw Err("unexpected end of program, missing '}'");
                }

                body.Add(this.Statement());
            }
            return new BlockS(body);
        }

        private void EndSimple()
        {
            if (this.Peek.Kind == TK.Newline || this.IsOp(";")) { this._p++; return; }
            if (this.IsOp("}") || this.Peek.Kind == TK.EOF)
            {
                return;
            }

            throw Err($"unexpected '{this.Peek.Text}'");
        }

        private Stmt Statement()
        {
            Shell.CheckStack();
            if (this.IsOp("{"))
            {
                return this.Block();
            }

            if (this.IsOp(";")) { this._p++; return new BlockS([]); }
            if (this.Peek.Kind == TK.Keyword)
            {
                switch (this.Peek.Text)
                {
                    case "if":
                    {
                        this._p++;
                        this.Expect("(");
                        var c = this.Expr(false);
                        this.Expect(")");
                        this.SkipNewlines();
                        var then = this.Statement();
                        int save = this._p;
                        this.SkipTerminators();
                        if (this.IsKw("else")) { this._p++; this.SkipNewlines(); return new IfS(c, then, this.Statement()); }
                        this._p = save;
                        return new IfS(c, then, null);
                    }
                    case "while":
                    {
                        this._p++;
                        this.Expect("(");
                        var c = this.Expr(false);
                        this.Expect(")");
                        if (this.IsOp(";")) { this._p++; return new WhileS(c, new BlockS([]), false); }
                        this.SkipNewlines();
                        return new WhileS(c, this.Statement(), false);
                    }
                    case "do":
                    {
                        this._p++;
                        this.SkipNewlines();
                        var body = this.Statement();
                        this.SkipTerminators();
                        if (!this.IsKw("while"))
                        {
                            throw Err("expected 'while' after 'do' body");
                        }

                        this._p++;
                        this.Expect("(");
                        var c = this.Expr(false);
                        this.Expect(")");
                        this.EndSimple();
                        return new WhileS(c, body, true);
                    }
                    case "for":
                    {
                        this._p++;
                        this.Expect("(");
                        if (this.Peek.Kind == TK.Name && this.PeekAt(1) is { Kind: TK.Keyword, Text: "in" } && this.PeekAt(2).Kind == TK.Name && this.PeekAt(3) is { Kind: TK.Op, Text: ")" })
                        {
                            var v = this.Peek.Text;
                            var arr = this.PeekAt(2).Text;
                            this._p += 4;
                            this.SkipNewlines();
                            return new ForInS(v, arr, this.Statement());
                        }
                        Stmt? init = this.IsOp(";") ? null : new ExprS(this.Expr(false));
                        this.Expect(";");
                        this.SkipNewlines();
                        Node? cond = this.IsOp(";") ? null : this.Expr(false);
                        this.Expect(";");
                        this.SkipNewlines();
                        Stmt? step = this.IsOp(")") ? null : new ExprS(this.Expr(false));
                        this.Expect(")");
                        if (this.IsOp(";")) { this._p++; return new ForS(init, cond, step, new BlockS([])); }
                        this.SkipNewlines();
                        return new ForS(init, cond, step, this.Statement());
                    }
                    case "next" or "break" or "continue" or "nextfile":
                    {
                        var k = this.Peek.Text == "nextfile" ? "next" : this.Peek.Text;
                        this._p++;
                        this.EndSimple();
                        return new SimpleS(k, null);
                    }
                    case "exit":
                    {
                        this._p++;
                        Node? arg = this.Peek.Kind is TK.Newline or TK.EOF || this.IsOp(";") || this.IsOp("}") ? null : this.Expr(false);
                        this.EndSimple();
                        return new SimpleS("exit", arg);
                    }
                    case "delete":
                    {
                        this._p++;
                        var name = this.Peek.Kind == TK.Name ? this.Peek.Text : throw Err("delete: expected array name");
                        this._p++;
                        List<Node>? keys = null;
                        if (this.Accept("[")) { keys = this.ExprList(false); this.Expect("]"); }
                        this.EndSimple();
                        return new DeleteS(name, keys);
                    }
                    case "print" or "printf":
                    {
                        bool printf = this.Peek.Text == "printf";
                        this._p++;
                        List<Node> args = [];
                        if (this.IsOp("("))
                        {
                            int save = this._p;
                            this._p++;
                            var list = this.ExprList(false);
                            if (this.Accept(")") && (this.Peek.Kind is TK.Newline or TK.EOF || this.IsOp(";") || this.IsOp("}") || this.IsOp(">") || this.IsOp(">>") || this.IsOp("|")))
                            {
                                args = list;
                            }
                            else { this._p = save; args = this.ExprList(true); }
                        }
                        else if (!(this.Peek.Kind is TK.Newline or TK.EOF || this.IsOp(";") || this.IsOp("}") || this.IsOp(">") || this.IsOp(">>") || this.IsOp("|")))
                        {
                            args = this.ExprList(true);
                        }

                        string? redir = null;
                        Node? dest = null;
                        if (this.IsOp(">") || this.IsOp(">>")) { redir = this.Peek.Text; this._p++; dest = this.Concat(true); }
                        else if (this.IsOp("|"))
                        {
                            throw new AwkError("output pipes (print | \"cmd\") are not supported");
                        }

                        this.EndSimple();
                        return new PrintS(printf, args, redir, dest);
                    }
                    case "return":
                    {
                        this._p++;
                        Node? value = this.Peek.Kind is TK.Newline or TK.EOF || this.IsOp(";") || this.IsOp("}") ? null : this.Expr(false);
                        this.EndSimple();
                        return new ReturnS(value);
                    }
                }
            }
            var e = this.Expr(false);
            this.EndSimple();
            return new ExprS(e);
        }

        private List<Node> ExprList(bool noGt)
        {
            var list = new List<Node> { this.Expr(noGt) };
            while (this.Accept(",")) { this.SkipNewlines(); list.Add(this.Expr(noGt)); }
            return list;
        }

        private static bool IsLValue(Node n) => n is VarN or FieldN or IndexN;

        private Node Expr(bool noGt)
        {
            Shell.CheckStack();
            var lhs = this.Ternary(noGt);
            if (this.Peek.Kind == TK.Op && s_assignOps.Contains(this.Peek.Text) && IsLValue(lhs))
            {
                var op = this.Peek.Text;
                this._p++;
                this.SkipNewlines();
                return new AssignN(lhs, op, this.Expr(noGt));
            }
            return lhs;
        }

        private Node Ternary(bool noGt)
        {
            var c = this.Or(noGt);
            if (!this.Accept("?"))
            {
                return c;
            }

            this.SkipNewlines();
            var a = this.Expr(noGt);
            this.SkipNewlines();
            this.Expect(":");
            this.SkipNewlines();
            return new CondN(c, a, this.Expr(noGt));
        }

        private Node Or(bool noGt)
        {
            var l = this.And(noGt);
            while (this.Accept("||")) { this.SkipNewlines(); l = new BinN("||", l, this.And(noGt)); }
            return l;
        }

        private Node And(bool noGt)
        {
            var l = this.In(noGt);
            while (this.Accept("&&")) { this.SkipNewlines(); l = new BinN("&&", l, this.In(noGt)); }
            return l;
        }

        private Node In(bool noGt)
        {
            var l = this.Match(noGt);
            while (this.IsKw("in"))
            {
                this._p++;
                var name = this.Peek.Kind == TK.Name ? this.Peek.Text : throw Err("expected array name after 'in'");
                this._p++;
                l = new InN([l], name);
            }
            return l;
        }

        private Node Match(bool noGt)
        {
            var l = this.Comparison(noGt);
            while (this.IsOp("~") || this.IsOp("!~"))
            {
                bool neg = this.Peek.Text == "!~";
                this._p++;
                l = new MatchN(l, this.Comparison(noGt), neg);
            }
            return l;
        }

        private Node Comparison(bool noGt)
        {
            var l = this.Concat(noGt);
            while (this.IsOp("|") && this.PeekAt(1) is { Kind: TK.Keyword, Text: "getline" })
            {
                this._p += 2;
                l = new GetlineN(this.GetlineTarget(), null, l);
            }
            if (this.Peek.Kind == TK.Op && this.Peek.Text is "<" or "<=" or "==" or "!=" or ">=" || (this.IsOp(">") && !noGt))
            {
                var op = this.Peek.Text;
                this._p++;
                return new BinN(op, l, this.Concat(noGt));
            }
            return l;
        }

        private bool StartsConcat() => this.Peek.Kind is TK.Num or TK.Str or TK.Name or TK.Func or TK.Call or TK.Regex || this.IsOp("$") || this.IsOp("(");

        /// <summary>
        /// Parses the optional variable after <c>getline</c>.
        /// </summary>
        private Node? GetlineTarget()
        {
            if (this.Peek.Kind != TK.Name && !this.IsOp("$"))
            {
                return null;
            }

            var target = this.Primary();
            return IsLValue(target) ? target : throw Err("getline: expected a variable");
        }

        private Node Concat(bool noGt)
        {
            var l = this.Additive();
            while (this.StartsConcat())
            {
                l = new ConcatN(l, this.Additive());
            }

            return l;
        }

        private Node Additive()
        {
            var l = this.Multiplicative();
            while (this.IsOp("+") || this.IsOp("-")) { var op = this.Peek.Text; this._p++; l = new BinN(op, l, this.Multiplicative()); }
            return l;
        }

        private Node Multiplicative()
        {
            var l = this.Unary();
            while (this.IsOp("*") || this.IsOp("/") || this.IsOp("%")) { var op = this.Peek.Text; this._p++; l = new BinN(op, l, this.Unary()); }
            return l;
        }

        private Node Unary()
        {
            Shell.CheckStack();
            if (this.IsOp("!") || this.IsOp("-") || this.IsOp("+")) { var op = this.Peek.Text; this._p++; return new UnN(op, this.Unary()); }
            return this.Power();
        }

        private Node Power()
        {
            var b = this.Postfix();
            if (this.IsOp("^") || this.IsOp("**")) { this._p++; return new BinN("^", b, this.Unary()); }
            return b;
        }

        private Node Postfix()
        {
            var e = this.Prefix();
            if (IsLValue(e) && (this.IsOp("++") || this.IsOp("--"))) { var inc = this.Peek.Text == "++"; this._p++; return new IncrN(e, inc, false); }
            return e;
        }

        private Node Prefix()
        {
            if (this.IsOp("++") || this.IsOp("--"))
            {
                var inc = this.Peek.Text == "++";
                this._p++;
                var t = this.Prefix();
                if (!IsLValue(t))
                {
                    throw Err("++ or -- needs a variable");
                }

                return new IncrN(t, inc, true);
            }
            return this.Primary();
        }

        private Node Primary()
        {
            var t = this.Peek;
            switch (t.Kind)
            {
                case TK.Num: this._p++; return new NumN(t.Num);
                case TK.Str: this._p++; return new StrN(t.Text);
                case TK.Regex: this._p++; return new RegexN(t.Text);
                case TK.Op when t.Text == "$":
                    this._p++;
                    return new FieldN(this.IsOp("++") || this.IsOp("--") ? this.Prefix() : this.Primary());
                case TK.Op when t.Text == "(":
                {
                    this._p++;
                    var list = this.ExprList(false);
                    this.Expect(")");
                    if (list.Count == 1)
                    {
                        return list[0];
                    }

                    if (!this.IsKw("in"))
                    {
                        throw Err("expected 'in' after (a, b)");
                    }

                    this._p++;
                    var name = this.Peek.Kind == TK.Name ? this.Peek.Text : throw Err("expected array name");
                    this._p++;
                    return new InN(list, name);
                }
                case TK.Op when t.Text is "-" or "+" or "!":
                    return this.Unary();
                case TK.Func:
                {
                    this._p++;
                    if (!this.Accept("("))
                    {
                        if (t.Text == "length")
                        {
                            return new CallN("length", []);
                        }

                        throw Err($"expected '(' after {t.Text}");
                    }
                    var args = this.IsOp(")") ? [] : this.ExprList(false);
                    this.Expect(")");
                    return new CallN(t.Text, args);
                }
                case TK.Name:
                {
                    this._p++;
                    if (this.Accept("["))
                    {
                        var keys = this.ExprList(false);
                        this.Expect("]");
                        return new IndexN(t.Text, keys);
                    }
                    return new VarN(t.Text);
                }
                case TK.Keyword when t.Text == "getline":
                {
                    this._p++;
                    var target = this.GetlineTarget();
                    Node? file = this.Accept("<") ? this.Primary() : null;
                    return new GetlineN(target, file, null);
                }
                case TK.Call:
                {
                    this._p++;
                    this.Expect("(");
                    var args = this.IsOp(")") ? [] : this.ExprList(false);
                    this.Expect(")");
                    return new UserCallN(t.Text, args);
                }
            }
            throw Err(t.Kind == TK.EOF ? "unexpected end of program" : $"unexpected '{t.Text}'");
        }
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Implements jq: a parser and evaluator for the jq language as agents use it.
/// </summary>
/// <remarks>
/// <para>
/// Supported are pipes, <c>,</c>, <c>//</c>, arithmetic, comparisons, <c>and</c>/<c>or</c>, object and array construction,
/// string interpolation and <c>@</c> formats, variables (<c>as $x</c> with destructuring, <c>--arg</c>, <c>--argjson</c>,
/// <c>$ENV</c>, <c>$ARGS</c>), <c>if</c>/<c>elif</c>/<c>else</c>, <c>try</c>/<c>catch</c>, <c>?</c>, <c>reduce</c>,
/// <c>foreach</c>, path expressions with assignment (<c>=</c>, <c>|=</c>, <c>+=</c> and the rest) and <c>del()</c>, and the
/// common builtins.
/// </para>
/// <para>
/// Values are <see langword="null"/>, <see cref="bool"/>, <see cref="double"/>, <see cref="string"/>,
/// <c>List&lt;object?&gt;</c> and <c>Dictionary&lt;string, object?&gt;</c>. Dictionaries keep insertion order, because
/// entries are never removed in place.
/// </para>
/// <para>
/// This mirrors python/src/topwater/commands/jq.py.
/// </para>
/// <para>
/// shortcut: there is no <c>label</c>/<c>break</c>, <c>input</c>/<c>inputs</c>, or strftime-style date
/// builtins (only <c>now</c>, <c>todate</c> and <c>fromdate</c>); add them if agents need them.
/// </para>
/// </remarks>
internal static class Jq
{
    public static void Register(Shell shell) => shell.Register("jq", Run);

    // ---------- errors ----------

    internal sealed class JqError(object? value) : Exception(value as string ?? Dump(value))
    {
        public object? Value { get; } = value;
    }

    private sealed class CompileError(string message) : Exception(message);

    // ---------- values ----------

    private static readonly CultureInfo s_inv = CultureInfo.InvariantCulture;

    internal static string TypeName(object? v) => v switch
    {
        null => "null",
        bool => "boolean",
        double => "number",
        string => "string",
        List<object?> => "array",
        _ => "object",
    };

    private static bool Truthy(object? v) => v is not (null or false);

    /// <summary>
    /// Formats a number with the shortest digits that round-trip, laid out like Python's repr and jq: <c>1e+17</c>,
    /// <c>1.5e-07</c>, <c>0.0001</c>.
    /// </summary>
    internal static string FormatNumber(double v)
    {
        if (double.IsNaN(v))
        {
            return "null";
        }

        if (double.IsInfinity(v))
        {
            return v > 0 ? "1.7976931348623157e+308" : "-1.7976931348623157e+308";
        }

        if (Math.Floor(v) == v && Math.Abs(v) < 1e17)
        {
            return ((long)v).ToString(s_inv);
        }

        var m = Regex.Match(v.ToString("R", s_inv), @"^(-?)(\d+)(?:\.(\d+))?(?:E([+-]\d+))?$");
        string sign = m.Groups[1].Value, intPart = m.Groups[2].Value.TrimStart('0'), frac = m.Groups[3].Value;
        int exp = m.Groups[4].Success ? int.Parse(m.Groups[4].Value, s_inv) : 0;
        int decExp = intPart.Length > 0 ? intPart.Length - 1 + exp : exp - (frac.Length - frac.TrimStart('0').Length) - 1;
        var digits = (intPart + frac).TrimStart('0').TrimEnd('0');
        if (decExp < -4 || decExp >= 16)
        {
            return $"{sign}{digits[0]}{(digits.Length > 1 ? "." + digits[1..] : "")}e{(decExp < 0 ? "-" : "+")}{Math.Abs(decExp):00}";
        }

        if (decExp < 0)
        {
            return sign + "0." + new string('0', -decExp - 1) + digits;
        }

        return sign + digits[..(decExp + 1)] + "." + digits[(decExp + 1)..];
    }

    private static string Quote(string s, bool asciiOnly = false)
    {
        var sb = new StringBuilder("\"");
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20 || c == 0x7F || (asciiOnly && c > 0x7E))
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>
    /// Serializes a value as jq does. <paramref name="indent"/> is the indentation per level; an empty string means compact
    /// output.
    /// </summary>
    internal static string Dump(object? v, string indent = "", bool sortKeys = false, bool asciiOnly = false)
    {
        var sb = new StringBuilder();
        Write(sb, v, indent, sortKeys, asciiOnly, 0);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? v, string indent, bool sortKeys, bool asciiOnly, int level)
    {
        Shell.CheckStack(); // A deep value or program must not overflow the host's stack.
        TooDeep(level);
        switch (v)
        {
            case null: sb.Append("null"); return;
            case bool b: sb.Append(b ? "true" : "false"); return;
            case double d: sb.Append(FormatNumber(d)); return;
            case string s: sb.Append(Quote(s, asciiOnly)); return;
        }
        bool isList = v is List<object?>;
        var list = v as List<object?>;
        var obj = v as Dictionary<string, object?>;
        int count = isList ? list!.Count : obj!.Count;
        if (count == 0) { sb.Append(isList ? "[]" : "{}"); return; }
        sb.Append(isList ? '[' : '{');
        var keys = obj == null ? null : sortKeys ? obj.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList() : obj.Keys.ToList();
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            if (indent.Length > 0)
            {
                sb.Append('\n'); for (int k = 0; k <= level; k++)
                {
                    sb.Append(indent);
                }
            }
            if (isList)
            {
                Write(sb, list![i], indent, sortKeys, asciiOnly, level + 1);
            }
            else
            {
                sb.Append(Quote(keys![i], asciiOnly)).Append(indent.Length > 0 ? ": " : ":");
                Write(sb, obj![keys[i]], indent, sortKeys, asciiOnly, level + 1);
            }
        }
        if (indent.Length > 0)
        {
            sb.Append('\n'); for (int k = 0; k < level; k++)
            {
                sb.Append(indent);
            }
        }
        sb.Append(isList ? ']' : '}');
    }

    private static int Rank(object? v) => v switch
    {
        null => 0,
        false => 1,
        true => 2,
        double => 3,
        string => 4,
        List<object?> => 5,
        _ => 6,
    };

    // A fixed cap on the levels of a value printed or compared, as for parsed input, so a deep value fails the same way
    // whatever stack the host gives the call: 50,000 levels printed on a big stack and failed on a small one.
    private static void TooDeep(int level)
    {
        if (level > MaxDepth)
        {
            throw new LimitExceeded("maximum nesting level exceeded", "nesting");
        }
    }

    /// <summary>
    /// Compares two values in jq's total order: null &lt; false &lt; true &lt; numbers &lt; strings &lt; arrays &lt;
    /// objects.
    /// </summary>
    internal static int Compare(object? a, object? b, int level = 0)
    {
        Shell.CheckStack();
        TooDeep(level);
        int ra = Rank(a), rb = Rank(b);
        if (ra != rb)
        {
            return ra < rb ? -1 : 1;
        }

        switch (a)
        {
            case double x: return x.CompareTo((double)b!);
            case string s: return Math.Sign(string.CompareOrdinal(s, (string)b!));
            case List<object?> la:
                var lb = (List<object?>)b!;
                for (int i = 0; i < Math.Min(la.Count, lb.Count); i++)
                {
                    int c = Compare(la[i], lb[i], level + 1);
                    if (c != 0)
                    {
                        return c;
                    }
                }
                return la.Count.CompareTo(lb.Count);
            case Dictionary<string, object?> oa:
                var ob = (Dictionary<string, object?>)b!;
                var ka = oa.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList<object?>();
                var kb = ob.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList<object?>();
                int kc = Compare(ka, kb);
                if (kc != 0)
                {
                    return kc;
                }

                foreach (var k in oa.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    int c = Compare(oa[k], ob[k], level + 1);
                    if (c != 0)
                    {
                        return c;
                    }
                }
                return 0;
        }
        return 0;
    }

    private static readonly IComparer<object?> s_order = Comparer<object?>.Create((a, b) => Compare(a, b));

    /// <summary>
    /// Sorts in jq's order. The framework's sort wraps any exception from the comparer, which used to hide the depth limit on
    /// deep values.
    /// </summary>
    private static List<T> SortedBy<T>(IEnumerable<T> items, Func<T, object?> key)
    {
        try { return items.OrderBy(key, s_order).ToList(); }
        catch (InvalidOperationException e) when (e.InnerException is LimitExceeded limit) { throw limit; }
    }

    // ---------- JSON input ----------

    /// <summary>
    /// Parses JSON values separated by whitespace, since jq accepts several documents in one input.
    /// </summary>
    internal static List<object?> ParseStream(string text)
    {
        var p = new JsonParser(text);
        var result = new List<object?>();
        while (true)
        {
            p.SkipSpace();
            if (p.AtEnd)
            {
                return result;
            }

            result.Add(p.Value());
        }
    }

    private sealed class JsonParser(string s)
    {
        private int _i;
        public bool AtEnd => this._i >= s.Length;

        public void SkipSpace()
        {
            while (this._i < s.Length && s[this._i] is ' ' or '\t' or '\r' or '\n')
            {
                this._i++;
            }
        }

        private ShellException Fail(string what)
        {
            int line = 1;
            for (int k = 0; k < Math.Min(this._i, s.Length); k++)
            {
                if (s[k] == '\n')
                {
                    line++;
                }
            }

            return new ShellException($"error (at <stdin>:{line}): Cannot parse input: {what} at line {line}", 2);
        }

        // A fixed cap, so deep input fails the same way whatever stack the host gives the call.
        private readonly CallBudget.Nesting _depth = CallBudget.Depth(MaxDepth, () => new LimitExceeded("maximum nesting level exceeded", "nesting"));

        public object? Value()
        {
            using var level = this._depth.Enter();
            return this.ValueAt();
        }

        private object? ValueAt()
        {
            this.SkipSpace();
            if (this.AtEnd)
            {
                throw this.Fail("Expecting value");
            }

            char c = s[this._i];
            switch (c)
            {
                case '{':
                {
                    this._i++;
                    var obj = new Dictionary<string, object?>();
                    this.SkipSpace();
                    if (this._i < s.Length && s[this._i] == '}') { this._i++; return obj; }
                    while (true)
                    {
                        this.SkipSpace();
                        if (this._i >= s.Length || s[this._i] != '"')
                        {
                            throw this.Fail("Expecting property name enclosed in double quotes");
                        }

                        var key = this.Str();
                        this.SkipSpace();
                        if (this._i >= s.Length || s[this._i] != ':')
                        {
                            throw this.Fail("Expecting ':' delimiter");
                        }

                        this._i++;
                        obj[key] = this.Value();
                        this.SkipSpace();
                        if (this._i < s.Length && s[this._i] == ',') { this._i++; continue; }
                        if (this._i < s.Length && s[this._i] == '}') { this._i++; return obj; }
                        throw this.Fail("Expecting ',' delimiter");
                    }
                }
                case '[':
                {
                    this._i++;
                    var list = new List<object?>();
                    this.SkipSpace();
                    if (this._i < s.Length && s[this._i] == ']') { this._i++; return list; }
                    while (true)
                    {
                        list.Add(this.Value());
                        this.SkipSpace();
                        if (this._i < s.Length && s[this._i] == ',') { this._i++; continue; }
                        if (this._i < s.Length && s[this._i] == ']') { this._i++; return list; }
                        throw this.Fail("Expecting ',' delimiter");
                    }
                }
                case '"': return this.Str();
            }
            if (string.CompareOrdinal(s, this._i, "true", 0, 4) == 0) { this._i += 4; return true; }
            if (string.CompareOrdinal(s, this._i, "false", 0, 5) == 0) { this._i += 5; return false; }
            if (string.CompareOrdinal(s, this._i, "null", 0, 4) == 0) { this._i += 4; return null; }
            var m = s_numberRe.Match(s, this._i);
            if (m.Success && m.Index == this._i && m.Length > 0)
            {
                this._i += m.Length;
                return double.Parse(m.Value, NumberStyles.Float, s_inv);
            }
            throw this.Fail("Expecting value");
        }

        private static readonly Regex s_numberRe = new(@"\G-?(0|[1-9]\d*)(\.\d+)?([eE][+-]?\d+)?");

        private string Str()
        {
            this._i++;
            var sb = new StringBuilder();
            while (true)
            {
                if (this._i >= s.Length)
                {
                    throw this.Fail("Unterminated string starting");
                }

                char c = s[this._i++];
                if (c == '"')
                {
                    return sb.ToString();
                }

                if (c < 0x20)
                {
                    throw this.Fail("Invalid control character");
                }

                if (c != '\\') { sb.Append(c); continue; }
                if (this._i >= s.Length)
                {
                    throw this.Fail("Unterminated string starting");
                }

                char e = s[this._i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case '"' or '\\' or '/': sb.Append(e); break;
                    case 'u':
                        if (this._i + 4 > s.Length || !s.Substring(this._i, 4).All(Uri.IsHexDigit))
                        {
                            throw this.Fail("Invalid \\uXXXX escape");
                        }

                        sb.Append((char)Convert.ToInt32(s.Substring(this._i, 4), 16));
                        this._i += 4;
                        break;
                    default: throw this.Fail("Invalid \\escape");
                }
            }
        }
    }

    // ---------- lexer ----------

    private enum Tk { Num, Str, Field, Var, Format, Ident, Op, Eof }

    private sealed record Token(Tk Kind, object? Value)
    {
        public string Text => this.Value as string ?? "";
    }

    private static readonly string[] s_punct = ["|=", "+=", "-=", "*=", "/=", "%=", "//=", "==", "!=", "<=", ">=", "//", "..",
        "|", ",", "=", "<", ">", "+", "-", "*", "/", "%", "(", ")", "[", "]", "{", "}", ":", ";", "?", "."];
    private static readonly HashSet<string> s_keywords = ["if", "then", "elif", "else", "end", "as", "reduce", "foreach", "try", "catch", "and", "or", "def", "label"];

    private static readonly Regex s_numTok = new(@"\G\d*\.?\d*([eE][+-]?\d+)?");
    private static readonly Regex s_identTok = new(@"\G[$@]?[A-Za-z_][A-Za-z0-9_]*(::[A-Za-z_][A-Za-z0-9_]*)*");
    private static readonly Regex s_fieldTok = new(@"\G[A-Za-z_][A-Za-z0-9_]*");

    private static List<Token> Lex(string src)
    {
        var toks = new List<Token>();
        int i = 0, n = src.Length;
        while (i < n)
        {
            char c = src[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '#') { while (i < n && src[i] != '\n') { i++; } continue; }
            if (c == '"')
            {
                var (parts, end) = LexString(src, i + 1);
                toks.Add(new(Tk.Str, parts));
                i = end;
                continue;
            }
            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < n && char.IsAsciiDigit(src[i + 1])))
            {
                var m = s_numTok.Match(src, i);
                toks.Add(new(Tk.Num, double.Parse(m.Value, NumberStyles.Float, s_inv)));
                i += m.Length;
                continue;
            }
            if (c == '.' && i + 1 < n && (char.IsAsciiLetter(src[i + 1]) || src[i + 1] == '_'))
            {
                var m = s_fieldTok.Match(src, i + 1);
                toks.Add(new(Tk.Field, m.Value));
                i += 1 + m.Length;
                continue;
            }
            if (c is '$' or '@' or '_' || char.IsAsciiLetter(c))
            {
                var m = s_identTok.Match(src, i);
                if (!m.Success)
                {
                    throw new CompileError($"syntax error, unexpected '{c}'");
                }

                var word = m.Value;
                i += m.Length;
                if (word[0] == '$')
                {
                    toks.Add(new(Tk.Var, word[1..]));
                }
                else if (word[0] == '@')
                {
                    toks.Add(new(Tk.Format, word[1..]));
                }
                else
                {
                    toks.Add(new(s_keywords.Contains(word) ? Tk.Op : Tk.Ident, word));
                }

                continue;
            }
            var p = s_punct.FirstOrDefault(op => string.CompareOrdinal(src, i, op, 0, op.Length) == 0)
                ?? throw new CompileError($"syntax error, unexpected '{c}'");
            toks.Add(new(Tk.Op, p));
            i += p.Length;
        }
        toks.Add(new(Tk.Eof, null));
        return toks;
    }

    /// <summary>
    /// Lexes the body of a string literal after the opening quote. The parts are strings and interpolations, each held as the
    /// source of its <c>\(...)</c>.
    /// </summary>
    private static (List<object> Parts, int End) LexString(string src, int i)
    {
        var parts = new List<object>();
        var buf = new StringBuilder();
        int n = src.Length;
        while (i < n && src[i] != '"')
        {
            char c = src[i];
            if (c != '\\') { buf.Append(c); i++; continue; }
            char e = i + 1 < n ? src[i + 1] : '\0';
            if (e == '(')
            {
                int depth = 1, j = i + 2;
                while (j < n && depth > 0)
                {
                    if (src[j] == '"') { j = LexString(src, j + 1).End; continue; }
                    if (src[j] == '(')
                    {
                        depth++;
                    }
                    else if (src[j] == ')')
                    {
                        depth--;
                    }

                    j++;
                }
                if (depth > 0)
                {
                    throw new CompileError("unterminated string interpolation");
                }

                if (buf.Length > 0) { parts.Add(buf.ToString()); buf.Clear(); }
                parts.Add(new Interp(src[(i + 2)..(j - 1)]));
                i = j;
                continue;
            }
            if (e == 'u' && i + 6 <= n && src.Substring(i + 2, 4).All(Uri.IsHexDigit))
            {
                int code = Convert.ToInt32(src.Substring(i + 2, 4), 16);
                i += 6;
                if (code is >= 0xD800 and < 0xDC00 && i + 6 <= n && src[i] == '\\' && src[i + 1] == 'u' && src.Substring(i + 2, 4).All(Uri.IsHexDigit))
                {
                    code = 0x10000 + ((code - 0xD800) << 10) + (Convert.ToInt32(src.Substring(i + 2, 4), 16) - 0xDC00);
                    i += 6;
                }
                buf.Append(code is >= 0xD800 and <= 0xDFFF ? "\uFFFD" : char.ConvertFromUtf32(code));
                continue;
            }
            buf.Append(e switch
            {
                'n' => '\n',
                't' => '\t',
                'r' => '\r',
                'b' => '\b',
                'f' => '\f',
                '"' => '"',
                '\\' => '\\',
                '/' => '/',
                _ => throw new CompileError($"invalid escape \\{e} in string literal"),
            });
            i += 2;
        }
        if (i >= n)
        {
            throw new CompileError("unterminated string literal");
        }

        if (buf.Length > 0 || parts.Count == 0)
        {
            parts.Add(buf.ToString());
        }

        return (parts, i + 1);
    }

    private sealed record Interp(string Source);

    // ---------- AST ----------

    private abstract record Node;
    private sealed record Identity : Node;
    private sealed record Lit(object? Value) : Node;
    private sealed record PipeN(Node L, Node R) : Node;
    private sealed record CommaN(Node L, Node R) : Node;
    private sealed record IndexN(Node Target, Node Key) : Node;
    private sealed record SliceN(Node Target, Node? Lo, Node? Hi) : Node;
    private sealed record IterateN(Node Target) : Node;
    private sealed record ArrayN(Node? Body) : Node;
    private sealed record ObjectN(List<(Node Key, Node Value)> Entries) : Node;
    private sealed record StringN(List<object> Parts, string? Fmt) : Node; // Each part is a string or a Node.
    private sealed record FormatN(string Name) : Node;
    private sealed record NegN(Node X) : Node;
    private sealed record BinOp(string Op, Node L, Node R) : Node;
    private sealed record AndN(Node L, Node R) : Node;
    private sealed record OrN(Node L, Node R) : Node;
    private sealed record AltN(Node L, Node R) : Node;
    private sealed record IfN(Node Cond, Node Then, Node? Else) : Node;
    private sealed record TryN(Node Body, Node? Handler) : Node;
    private sealed record VarN(string Name) : Node;
    private sealed record AsN(Node Source, Pat Pattern, Node Body) : Node;
    private sealed record ReduceN(Node Source, Pat Pattern, Node Init, Node Update) : Node;
    private sealed record ForeachN(Node Source, Pat Pattern, Node Init, Node Update, Node? Extract) : Node;
    private sealed record AssignN(string Op, Node L, Node R) : Node;
    private sealed record CallN(string Name, List<Node> Args) : Node;
    private sealed record DefN(string Key, List<string> Params, Node Body, Node Rest) : Node; // The key is name/arity, and a $param keeps its $.

    private abstract record Pat;
    private sealed record VarPat(string Name) : Pat;
    private sealed record ArrayPat(List<Pat> Items) : Pat;
    private sealed record ObjectPat(List<(Node Key, Pat Value)> Entries) : Pat;

    // ---------- parser ----------

    /// <summary>
    /// Parses by recursive descent over jq's precedence levels, lowest first: <c>|</c>, <c>,</c>, <c>//</c>, assignment,
    /// <c>or</c>, <c>and</c>, comparison, <c>+ -</c>, <c>* / %</c>, unary minus, and postfix (<c>.a [i] [] ?</c>).
    /// </summary>
    private sealed class Parser(string src)
    {
        private readonly List<Token> _t = Lex(src);
        private int _p;

        private Token Peek(int k = 0) => this._t[Math.Min(this._p + k, this._t.Count - 1)];
        private bool IsOp(params string[] ops) => this.Peek() is { Kind: Tk.Op } t && ops.Contains(t.Text);
        private Token Take() => this._t[this._p++];

        private void Expect(string op)
        {
            if (!this.IsOp(op))
            {
                throw this.Unexpected();
            }

            this._p++;
        }

        private CompileError Unexpected()
        {
            var t = this.Peek();
            return new CompileError("syntax error, unexpected " + (t.Kind == Tk.Eof ? "end of file" : t.Kind == Tk.Str ? "'\"'" : $"'{(t.Value is double d ? FormatNumber(d) : t.Text)}'"));
        }

        public Node Parse()
        {
            var node = this.Pipe();
            if (this.Peek().Kind != Tk.Eof)
            {
                throw this.Unexpected();
            }

            return node;
        }

        private Node Pipe()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            if (this.IsOp("def"))
            {
                this._p++;
                var t = this.Peek();
                if (t.Kind != Tk.Ident || t.Text is "true" or "false" or "null")
                {
                    throw new CompileError(this.Unexpected().Message + ", expecting IDENT");
                }

                this._p++;
                var ps = new List<string>();
                if (this.IsOp("("))
                {
                    this._p++;
                    while (true)
                    {
                        var q = this.Peek();
                        if (q.Kind is not (Tk.Ident or Tk.Var))
                        {
                            throw new CompileError(this.Unexpected().Message + ", expecting IDENT or $name");
                        }

                        this._p++;
                        ps.Add((q.Kind == Tk.Var ? "$" : "") + q.Text);
                        if (!this.IsOp(";"))
                        {
                            break;
                        }

                        this._p++;
                    }
                    this.Expect(")");
                }
                this.Expect(":");
                var body = this.Pipe();
                this.Expect(";");
                return new DefN($"{t.Text}/{ps.Count}", ps, body, this.Pipe());
            }
            var left = this.Comma();
            if (this.IsOp("as"))
            {
                this._p++;
                var pattern = this.Pattern();
                this.Expect("|");
                return new AsN(left, pattern, this.Pipe());
            }
            if (this.IsOp("|")) { this._p++; return new PipeN(left, this.Pipe()); }
            return left;
        }

        private Pat Pattern()
        {
            Shell.CheckStack();
            var t = this.Peek();
            if (t.Kind == Tk.Var) { this._p++; return new VarPat(t.Text); }
            if (this.IsOp("["))
            {
                this._p++;
                var items = new List<Pat> { this.Pattern() };
                while (this.IsOp(",")) { this._p++; items.Add(this.Pattern()); }
                this.Expect("]");
                return new ArrayPat(items);
            }
            if (this.IsOp("{"))
            {
                this._p++;
                var entries = new List<(Node, Pat)>();
                while (true)
                {
                    var k = this.Peek();
                    if (k.Kind == Tk.Var) { this._p++; entries.Add((new Lit(k.Text), new VarPat(k.Text))); }
                    else
                    {
                        var key = this.ObjectKey();
                        this.Expect(":");
                        entries.Add((key, this.Pattern()));
                    }
                    if (!this.IsOp(","))
                    {
                        break;
                    }

                    this._p++;
                }
                this.Expect("}");
                return new ObjectPat(entries);
            }
            throw this.Unexpected();
        }

        private Node Comma()
        {
            var left = this.Alternative();
            while (this.IsOp(",")) { this._p++; left = new CommaN(left, this.Alternative()); }
            return left;
        }

        private Node Alternative()
        {
            Shell.CheckStack();
            var left = this.Assignment();
            if (this.IsOp("//")) { this._p++; return new AltN(left, this.Alternative()); }
            return left;
        }

        private Node Assignment()
        {
            var left = this.OrExpr();
            if (this.IsOp("=", "|=", "+=", "-=", "*=", "/=", "%=", "//=")) { var op = this.Take().Text; return new AssignN(op, left, this.Alternative()); }
            return left;
        }

        private Node OrExpr()
        {
            var left = this.AndExpr();
            while (this.IsOp("or")) { this._p++; left = new OrN(left, this.AndExpr()); }
            return left;
        }

        private Node AndExpr()
        {
            var left = this.Comparison();
            while (this.IsOp("and")) { this._p++; left = new AndN(left, this.Comparison()); }
            return left;
        }

        private Node Comparison()
        {
            var left = this.Additive();
            if (this.IsOp("==", "!=", "<", "<=", ">", ">=")) { var op = this.Take().Text; return new BinOp(op, left, this.Additive()); }
            return left;
        }

        private Node Additive()
        {
            var left = this.Multiplicative();
            while (this.IsOp("+", "-")) { var op = this.Take().Text; left = new BinOp(op, left, this.Multiplicative()); }
            return left;
        }

        private Node Multiplicative()
        {
            var left = this.Unary();
            while (this.IsOp("*", "/", "%")) { var op = this.Take().Text; left = new BinOp(op, left, this.Unary()); }
            return left;
        }

        private Node Unary()
        {
            Shell.CheckStack();
            if (this.IsOp("-")) { this._p++; return new NegN(this.Unary()); }
            return this.Postfix();
        }

        // Every nested term passes here. A fixed cap, as for parsed input, so a program nested 50,000 deep fails as it is
        // parsed whatever stack the host gives the call, not later and differently while it runs.
        private readonly CallBudget.Nesting _depth = CallBudget.Depth(MaxDepth, () => new LimitExceeded("maximum nesting level exceeded", "nesting"));

        private Node Postfix()
        {
            using var level = this._depth.Enter();
            var node = this.Primary();
            while (true)
            {
                var t = this.Peek();
                if (t.Kind == Tk.Field) { this._p++; node = new IndexN(node, new Lit(t.Text)); }
                else if (this.IsOp(".") && this.Peek(1).Kind == Tk.Str) { this._p++; node = new IndexN(node, this.StringLit(null)); }
                else if (this.IsOp("[") || (this.IsOp(".") && this.Peek(1) is { Kind: Tk.Op, Text: "[" }))
                {
                    if (this.IsOp("."))
                    {
                        this._p++;
                    }

                    node = this.Bracket(node);
                }
                else if (this.IsOp("?")) { this._p++; node = new TryN(node, null); }
                else
                {
                    return node;
                }
            }
        }

        private Node Bracket(Node target)
        {
            this.Expect("[");
            if (this.IsOp("]")) { this._p++; return new IterateN(target); }
            if (this.IsOp(":"))
            {
                this._p++;
                var hi = this.Pipe();
                this.Expect("]");
                return new SliceN(target, null, hi);
            }
            var idx = this.Pipe();
            if (this.IsOp(":"))
            {
                this._p++;
                var hi = this.IsOp("]") ? null : this.Pipe();
                this.Expect("]");
                return new SliceN(target, idx, hi);
            }
            this.Expect("]");
            return new IndexN(target, idx);
        }

        private Node StringLit(string? fmt)
        {
            var parts = (List<object>)this.Take().Value!;
            var outParts = parts.Select(p => p is Interp ip ? (object)new Parser(ip.Source).Parse() : p).ToList();
            if (outParts is [string only] && fmt == null)
            {
                return new Lit(only);
            }

            return new StringN(outParts, fmt);
        }

        private Node ObjectKey()
        {
            var t = this.Peek();
            if (t.Kind == Tk.Ident || (t.Kind == Tk.Op && s_keywords.Contains(t.Text))) { this._p++; return new Lit(t.Text); }
            if (t.Kind == Tk.Var) { this._p++; return new VarN(t.Text); }
            if (t.Kind == Tk.Str)
            {
                return this.StringLit(null);
            }

            if (t.Kind == Tk.Format && this.Peek(1).Kind == Tk.Str) { this._p++; return this.StringLit(t.Text); }
            if (this.IsOp("("))
            {
                this._p++;
                var key = this.Pipe();
                this.Expect(")");
                return key;
            }
            throw this.Unexpected();
        }

        private Node Primary()
        {
            var t = this.Peek();
            switch (t.Kind)
            {
                case Tk.Num: this._p++; return new Lit(t.Value);
                case Tk.Str: return this.StringLit(null);
                case Tk.Format:
                    this._p++;
                    return this.Peek().Kind == Tk.Str ? this.StringLit(t.Text) : new FormatN(t.Text);
                case Tk.Field: this._p++; return new IndexN(new Identity(), new Lit(t.Text));
                case Tk.Var: this._p++; return new VarN(t.Text);
                case Tk.Ident:
                    this._p++;
                    if (t.Text == "true")
                    {
                        return new Lit(true);
                    }

                    if (t.Text == "false")
                    {
                        return new Lit(false);
                    }

                    if (t.Text == "null")
                    {
                        return new Lit(null);
                    }

                    var args = new List<Node>();
                    if (this.IsOp("("))
                    {
                        this._p++;
                        args.Add(this.Pipe());
                        while (this.IsOp(";")) { this._p++; args.Add(this.Pipe()); }
                        this.Expect(")");
                    }
                    return new CallN(t.Text, args);
                case Tk.Op: break;
                default: throw this.Unexpected();
            }
            switch (t.Text)
            {
                case ".":
                    this._p++;
                    if (this.Peek().Kind == Tk.Str)
                    {
                        return new IndexN(new Identity(), this.StringLit(null));
                    }

                    if (this.IsOp("["))
                    {
                        return this.Bracket(new Identity());
                    }

                    return new Identity();
                case "..": this._p++; return new CallN("recurse", []);
                case "(":
                {
                    this._p++;
                    var node = this.Pipe();
                    this.Expect(")");
                    return node;
                }
                case "[":
                {
                    this._p++;
                    if (this.IsOp("]")) { this._p++; return new ArrayN(null); }
                    var node = this.Pipe();
                    this.Expect("]");
                    return new ArrayN(node);
                }
                case "{": return this.Object();
                case "if": return this.If();
                case "try":
                {
                    this._p++;
                    var body = this.Postfix();
                    Node? handler = null;
                    if (this.IsOp("catch")) { this._p++; handler = this.Postfix(); }
                    return new TryN(body, handler);
                }
                case "reduce" or "foreach":
                {
                    this._p++;
                    var source = this.Postfix();
                    this.Expect("as");
                    var pattern = this.Pattern();
                    this.Expect("(");
                    var init = this.Pipe();
                    this.Expect(";");
                    var update = this.Pipe();
                    Node? extract = null;
                    if (t.Text == "foreach" && this.IsOp(";")) { this._p++; extract = this.Pipe(); }
                    this.Expect(")");
                    return t.Text == "reduce" ? new ReduceN(source, pattern, init, update) : new ForeachN(source, pattern, init, update, extract);
                }
            }
            throw this.Unexpected();
        }

        private Node If()
        {
            Shell.CheckStack();
            this._p++;
            var cond = this.Pipe();
            this.Expect("then");
            var then = this.Pipe();
            if (this.IsOp("elif"))
            {
                return new IfN(cond, then, this.If());
            }

            Node? other = null;
            if (this.IsOp("else")) { this._p++; other = this.Pipe(); }
            this.Expect("end");
            return new IfN(cond, then, other);
        }

        private Node Object()
        {
            this.Expect("{");
            var entries = new List<(Node, Node)>();
            while (!this.IsOp("}"))
            {
                var key = this.ObjectKey();
                Node value;
                if (this.IsOp(":"))
                {
                    this._p++;
                    value = this.Alternative();
                    while (this.IsOp("|")) { this._p++; value = new PipeN(value, this.Alternative()); }
                }
                else if (key is VarN v) { value = v; key = new Lit(v.Name); }
                else
                {
                    value = new IndexN(new Identity(), key);
                }

                entries.Add((key, value));
                if (!this.IsOp(","))
                {
                    break;
                }

                this._p++;
            }
            this.Expect("}");
            return new ObjectN(entries);
        }
    }

    // ---------- evaluation helpers ----------

    private static string Brief(object? v)
    {
        var text = Dump(v);
        return text.Length <= 11 ? text : text[..10] + "...";
    }

    private static string ErrType(object? v) => $"{TypeName(v)} ({Brief(v)})";

    private static object? Index(object? v, object? k)
    {
        switch (k)
        {
            case string key:
                if (v == null)
                {
                    return null;
                }

                if (v is Dictionary<string, object?> o)
                {
                    return o.GetValueOrDefault(key);
                }

                throw new JqError($"Cannot index {TypeName(v)} with \"{key}\"");
            case double d:
                if (v == null)
                {
                    return null;
                }

                if (v is List<object?> l)
                {
                    long i = (long)Math.Floor(d);
                    if (i < 0)
                    {
                        i += l.Count;
                    }

                    return i >= 0 && i < l.Count ? l[(int)i] : null;
                }
                throw new JqError($"Cannot index {TypeName(v)} with number");
            case Dictionary<string, object?> slice when v is null or List<object?> or string:
                return Slice(v, slice.GetValueOrDefault("start"), slice.GetValueOrDefault("end"));
            case List<object?> sub when v is List<object?>:
                return Indices(v, sub);
        }
        throw new JqError($"Cannot index {TypeName(v)} with {TypeName(k)}");
    }

    private static (int, int) SliceBounds(int n, object? lo, object? hi)
    {
        int Clamp(object? x, int dflt)
        {
            if (x == null)
            {
                return dflt;
            }

            if (x is not double d)
            {
                throw new JqError("Start and end indices of an array slice must be numbers");
            }

            long i = (long)Math.Floor(d);
            if (i < 0)
            {
                i += n;
            }

            return (int)Math.Max(0, Math.Min(n, i));
        }
        int a = Clamp(lo, 0), b = Clamp(hi, n);
        return (a, Math.Max(a, b));
    }

    private static object? Slice(object? v, object? lo, object? hi)
    {
        switch (v)
        {
            case null: return null;
            case List<object?> l: { var (a, b) = SliceBounds(l.Count, lo, hi); return l.GetRange(a, b - a); }
            case string s: { var (a, b) = SliceBounds(s.Length, lo, hi); return s[a..b]; }
        }
        throw new JqError($"Cannot index {TypeName(v)} with object");
    }

    private static object? Indices(object? v, object? sub)
    {
        if (v == null)
        {
            return null;
        }

        if (v is string s && sub is string t)
        {
            if (t.Length == 0)
            {
                return null;
            }

            var r = new List<object?>();
            for (int i = 0; i < s.Length; i++)
            {
                if (string.CompareOrdinal(s, i, t, 0, t.Length) == 0 && i + t.Length <= s.Length)
                {
                    r.Add((double)i);
                }
            }

            return r;
        }
        if (v is List<object?> l)
        {
            var needle = sub as List<object?> ?? [sub];
            if (needle.Count == 0)
            {
                return null;
            }

            var r = new List<object?>();
            for (int i = 0; i + needle.Count <= l.Count; i++)
            {
                if (needle.Select((x, k) => Compare(l[i + k], x) == 0).All(b => b))
                {
                    r.Add((double)i);
                }
            }

            return r;
        }
        throw new JqError($"Cannot determine indices of {TypeName(sub)} in {TypeName(v)}");
    }

    private static List<object?> Iterate(object? v) => v switch
    {
        List<object?> l => l,
        Dictionary<string, object?> o => o.Values.ToList(),
        null => throw new JqError("Cannot iterate over null"),
        _ => throw new JqError($"Cannot iterate over {ErrType(v)}"),
    };

    // jq runs synchronously on one thread, so the call's budget can ride along with it instead of passing through every call.
    [ThreadStatic] private static CallBudget? s_budget;
    [ThreadStatic] private static long s_work; // The helpers' steps in this run; other commands' don't count against it.
    [ThreadStatic] private static DateTime s_now;
    [ThreadStatic] private static CancellationToken s_ct;

    private const long MaxSteps = 20_000_000;
    private const int MaxDepth = 10_000; // Levels of a value: parsed input, a path, recurse.

    /// <summary>
    /// Counts <paramref name="n"/> steps of the interpreter, or elements of work for the helpers that walk or copy a whole
    /// value (paths, <c>..</c>), against the call's budget: at most <see cref="MaxSteps"/> for one run, within the call's time.
    /// </summary>
    private static void Work(long n)
    {
        if (s_budget is not { } budget)
        {
            return;
        }

        budget.Step(s_ct, n);
        if ((s_work += n) > MaxSteps)
        {
            throw new JqError("too many steps (possible infinite loop)");
        }
    }

    private static T Sized<T>(T value, long size)
    {
        if (s_budget is { } budget && size > budget.MaxBytes)
        {
            throw Shell.TooLarge("jq: value", budget.MaxBytes, "produce smaller values or stream them with .[]");
        }

        return value;
    }

    private static object? Arith(string op, object? a, object? b)
    {
        switch (op)
        {
            case "+":
                if (a == null)
                {
                    return b;
                }

                if (b == null)
                {
                    return a;
                }

                if (a is double x1 && b is double y1)
                {
                    return x1 + y1;
                }

                if (a is string s1 && b is string t1)
                {
                    return Sized(s1, s1.Length + (long)t1.Length) + t1;
                }

                if (a is List<object?> l1 && b is List<object?> m1)
                {
                    return Sized(l1, 8L * (l1.Count + m1.Count)).Concat(m1).ToList(); // An element costs at least a reference.
                }

                if (a is Dictionary<string, object?> o1 && b is Dictionary<string, object?> p1)
                {
                    var r = new Dictionary<string, object?>(o1);
                    foreach (var (k, v) in p1)
                    {
                        r[k] = v;
                    }

                    return r;
                }
                break;
            case "-":
                if (a is double x2 && b is double y2)
                {
                    return x2 - y2;
                }

                if (a is List<object?> l2 && b is List<object?> m2)
                {
                    return l2.Where(x => m2.All(y => Compare(x, y) != 0)).ToList();
                }

                break;
            case "*":
                if (a is double x3 && b is double y3)
                {
                    return x3 * y3;
                }

                if ((a is string && b is double) || (b is string && a is double))
                {
                    var (s, k) = a is string sa ? (sa, (double)b!) : ((string)b!, (double)a!);
                    return k > 0 ? string.Concat(Enumerable.Repeat(Sized(s, (long)Math.Min(s.Length * Math.Ceiling(k), long.MaxValue)), (int)Math.Ceiling(k))) : null;
                }
                if (a is Dictionary<string, object?> o3 && b is Dictionary<string, object?> p3)
                {
                    return DeepMerge(o3, p3);
                }

                break;
            case "/" or "%":
                if (a is double x4 && b is double y4)
                {
                    if (op == "/" ? y4 == 0 : (long)y4 == 0)
                    {
                        throw new JqError($"{ErrType(a)} and {ErrType(b)} cannot be divided because the divisor is zero");
                    }

                    return op == "/" ? x4 / y4 : (double)((long)x4 % (long)y4);
                }
                if (op == "/" && a is string s4 && b is string t4)
                {
                    return SplitString(s4, t4);
                }

                break;
        }
        var verb = op switch { "+" => "added", "-" => "subtracted", "*" => "multiplied", _ => "divided" };
        throw new JqError($"{ErrType(a)} and {ErrType(b)} cannot be {verb}");
    }

    private static Dictionary<string, object?> DeepMerge(Dictionary<string, object?> a, Dictionary<string, object?> b)
    {
        Shell.CheckStack();
        var r = new Dictionary<string, object?>(a);
        foreach (var (k, v) in b)
        {
            r[k] = r.GetValueOrDefault(k) is Dictionary<string, object?> x && v is Dictionary<string, object?> y ? DeepMerge(x, y) : v;
        }

        return r;
    }

    private static List<object?> SplitString(string s, string sep) =>
        s.Length == 0 ? [] : sep.Length == 0 ? s.Select(c => (object?)c.ToString()).ToList() : s.Split(sep).Select(x => (object?)x).ToList();

    private static string ToStr(object? v) => v as string ?? Dump(v);

    private static (Regex Re, bool Global) MakeRegex(object? pattern, object? flags)
    {
        if (pattern is not string p)
        {
            throw new JqError($"{ErrType(pattern)} cannot be matched, as it is not a string");
        }

        if (flags != null && flags is not string)
        {
            throw new JqError($"{ErrType(flags)} is not a string");
        }

        var f = (string?)flags ?? "";
        var opts = RegexOptions.None;
        foreach (var c in f)
        {
            if (c == 'i')
            {
                opts |= RegexOptions.IgnoreCase;
            }
            else if (c == 'x')
            {
                opts |= RegexOptions.IgnorePatternWhitespace;
            }
            else if (c == 's')
            {
                opts |= RegexOptions.Singleline;
            }
            else if (!"gnlp".Contains(c))
            {
                throw new JqError($"{f} is not a valid modifier string");
            }
        }
        try { return (new Regex(p, opts, Shell.RegexTimeout), f.Contains('g')); }
        catch (ArgumentException e) { throw new JqError($"{p} (at offset 0) is not a valid regex: {e.Message}"); }
    }

    private static List<Match> Matches(Regex re, string s, bool global) =>
        global ? re.Matches(s).ToList() : re.Match(s) is { Success: true } m ? [m] : [];

    private static IEnumerable<string> NamedGroups(Regex re) => re.GetGroupNames().Where(n => !int.TryParse(n, out _));

    private static Dictionary<string, object?> MatchObject(Regex re, Match m)
    {
        var caps = new List<object?>();
        foreach (int g in re.GetGroupNumbers().Where(g => g > 0))
        {
            var grp = m.Groups[g];
            var name = re.GroupNameFromNumber(g);
            caps.Add(new Dictionary<string, object?>
            {
                ["offset"] = grp.Success ? (double)grp.Index : -1.0, ["length"] = (double)(grp.Success ? grp.Length : 0),
                ["string"] = grp.Success ? grp.Value : null, ["name"] = int.TryParse(name, out _) ? null : name,
            });
        }
        return new() { ["offset"] = (double)m.Index, ["length"] = (double)m.Length, ["string"] = m.Value, ["captures"] = caps };
    }

    private static string Format(string fmt, object? v)
    {
        switch (fmt)
        {
            case "text": return ToStr(v);
            case "json": return Dump(v);
            case "csv" or "tsv":
                if (v is not List<object?> row)
                {
                    throw new JqError($"{ErrType(v)} cannot be {fmt}-formatted, only an array can be");
                }

                return string.Join(fmt == "csv" ? "," : "\t", row.Select(x => x switch
                {
                    List<object?> or Dictionary<string, object?> => throw new JqError($"{ErrType(x)} is not valid in a csv row"),
                    null => "",
                    string s => fmt == "csv" ? "\"" + s.Replace("\"", "\"\"") + "\"" : s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r"),
                    _ => ToStr(x),
                }));
            case "html":
                return ToStr(v).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("'", "&#39;").Replace("\"", "&quot;");
            case "uri":
                var sb = new StringBuilder();
                foreach (var b in Encoding.UTF8.GetBytes(ToStr(v)))
                {
                    if (char.IsAsciiLetterOrDigit((char)b) || "-_.~".Contains((char)b))
                    {
                        sb.Append((char)b);
                    }
                    else
                    {
                        sb.Append('%').Append(b.ToString("X2"));
                    }
                }

                return sb.ToString();
            case "sh":
                return string.Join(" ", (v as List<object?> ?? [v]).Select(x => x switch
                {
                    List<object?> or Dictionary<string, object?> => throw new JqError($"{ErrType(x)} can not be escaped for shell"),
                    string s => "'" + s.Replace("'", "'\\''") + "'",
                    _ => ToStr(x),
                }));
            case "base64": return Convert.ToBase64String(Encoding.UTF8.GetBytes(ToStr(v)));
            case "base64d":
                var t = ToStr(v).TrimEnd('=');
                try { return Encoding.UTF8.GetString(Convert.FromBase64String(t + new string('=', (4 - t.Length % 4) % 4))); }
                catch (FormatException) { throw new JqError($"{ErrType(v)} is not valid base64 data"); }
        }
        throw new JqError($"{fmt} is not a valid format");
    }

    private static IEnumerable<List<object?>> AllPaths(object? v, bool leafOnly = false, List<object?>? prefix = null)
    {
        Shell.CheckStack();
        prefix ??= [];
        IEnumerable<(object? Key, object? Value)> items = v switch
        {
            Dictionary<string, object?> o => o.Select(p => ((object?)p.Key, p.Value)).ToList(),
            List<object?> l => l.Select((x, i) => ((object?)(double)i, x)).ToList(),
            _ => [],
        };
        foreach (var (k, x) in items)
        {
            Work(prefix.Count + 1);
            var p = new List<object?>(prefix) { k };
            if (!leafOnly || x is not (List<object?> or Dictionary<string, object?>))
            {
                yield return p;
            }

            foreach (var q in AllPaths(x, leafOnly, p))
            {
                yield return q;
            }
        }
    }

    private static IEnumerable<object?> Recurse(object? v)
    {
        Shell.CheckStack();
        yield return v;
        if (v is List<object?> or Dictionary<string, object?>)
        {
            foreach (var x in Iterate(v).ToList())
            {
                foreach (var y in Recurse(x)) { Work(1); yield return y; }
            }
        }
    }

    private static object? GetPath(object? v, object? path)
    {
        if (path is not List<object?> p)
        {
            throw new JqError("Path must be specified as an array");
        }

        foreach (var k in p)
        {
            if (v == null)
            {
                return null;
            }

            v = Index(v, k);
        }
        return v;
    }

    private static object? SetPath(object? v, object? path, object? value) =>
        path is List<object?> p ? SetPath(v, p, 0, value) : throw new JqError("Path must be specified as an array");

    /// <summary>
    /// Sets the value at the path from <paramref name="at"/> on. It goes by position, because copying the rest of the path at
    /// every level would be quadratic in its length.
    /// </summary>
    private static object? SetPath(object? v, List<object?> p, int at, object? value)
    {
        // A fixed cap, as for parsed input, so a long path fails the same way whatever stack the host gives the call.
        if (at > MaxDepth)
        {
            throw new LimitExceeded("maximum nesting level exceeded", "nesting");
        }

        Shell.CheckStack();
        Work(1);
        if (at == p.Count)
        {
            return value;
        }

        var k = p[at];
        int rest = at + 1;
        switch (k)
        {
            case string key:
            {
                v ??= new Dictionary<string, object?>();
                if (v is not Dictionary<string, object?> o)
                {
                    throw new JqError($"Cannot index {TypeName(v)} with \"{key}\"");
                }

                return new Dictionary<string, object?>(o) { [key] = SetPath(o.GetValueOrDefault(key), p, rest, value) };
            }
            case double d:
            {
                v ??= new List<object?>();
                if (v is not List<object?> l)
                {
                    throw new JqError($"Cannot index {TypeName(v)} with number");
                }

                long i = (long)d;
                if (i < 0)
                {
                    i += l.Count;
                    if (i < 0)
                    {
                        throw new JqError("Out of bounds negative array index");
                    }
                }
                if (i > 100_000_000)
                {
                    throw new JqError("Array index too large");
                }

                var r = new List<object?>(l);
                while (r.Count <= i)
                {
                    r.Add(null);
                }

                r[(int)i] = SetPath(r[(int)i], p, rest, value);
                return r;
            }
            case Dictionary<string, object?> slice:
            {
                v ??= new List<object?>();
                if (v is not List<object?> l)
                {
                    throw new JqError($"Cannot update field at object index of {TypeName(v)}");
                }

                var (a, b) = SliceBounds(l.Count, slice.GetValueOrDefault("start"), slice.GetValueOrDefault("end"));
                if (SetPath(l.GetRange(a, b - a), p, rest, value) is not List<object?> repl)
                {
                    throw new JqError("A slice of an array can only be assigned another array");
                }

                return l.Take(a).Concat(repl).Concat(l.Skip(b)).ToList();
            }
        }
        throw new JqError($"Invalid path component {Dump(k)}");
    }

    private static object? DelPaths(object? v, IEnumerable<object?> paths)
    {
        foreach (var p in SortedBy(paths, x => x).AsEnumerable().Reverse())
        {
            v = DelPath(v, (List<object?>)p!);
        }

        return v;
    }

    private static object? DelPath(object? v, List<object?> path, int at = 0)
    {
        Shell.CheckStack();
        Work(1);
        if (at == path.Count || v == null)
        {
            return null;
        }

        var k = path[at];
        if (path.Count - at > 1)
        {
            var child = Index(v, k);
            return child == null ? v : SetPath(v, new List<object?> { k }, DelPath(child, path, at + 1));
        }
        switch (k)
        {
            case string key:
                if (v is not Dictionary<string, object?> o)
                {
                    throw new JqError($"Cannot delete field at object index of {TypeName(v)}");
                }

                return o.Where(p => p.Key != key).ToDictionary(p => p.Key, p => p.Value);
            case double d:
                if (v is not List<object?> l)
                {
                    throw new JqError($"Cannot delete field at index of {TypeName(v)}");
                }

                long i = (long)d + (d < 0 ? l.Count : 0);
                return i >= 0 && i < l.Count ? l.Where((_, idx) => idx != i).ToList() : l;
            case Dictionary<string, object?> slice when v is List<object?> sl:
                var (a, b) = SliceBounds(sl.Count, slice.GetValueOrDefault("start"), slice.GetValueOrDefault("end"));
                return sl.Take(a).Concat(sl.Skip(b)).ToList();
        }
        throw new JqError($"Invalid path component {Dump(k)}");
    }

    private static List<object?> ToEntries(object? v) => v switch
    {
        Dictionary<string, object?> o => o.Select(p => (object?)new Dictionary<string, object?> { ["key"] = p.Key, ["value"] = p.Value }).ToList(),
        List<object?> l => l.Select((x, i) => (object?)new Dictionary<string, object?> { ["key"] = (double)i, ["value"] = x }).ToList(),
        _ => throw new JqError($"{ErrType(v)} has no keys"),
    };

    private static Dictionary<string, object?> FromEntries(object? entries)
    {
        var r = new Dictionary<string, object?>();
        foreach (var e in Iterate(entries))
        {
            if (e is not Dictionary<string, object?> o)
            {
                throw new JqError($"Cannot index {TypeName(e)} with \"key\"");
            }

            var k = new[] { "key", "k", "name", "Name", "Key", "K" }.Select(n => o.GetValueOrDefault(n)).FirstOrDefault(x => x != null);
            var key = k switch
            {
                double d => FormatNumber(d),
                bool b => b ? "true" : "false",
                null => "null",
                string s => s,
                _ => throw new JqError($"Cannot use {ErrType(k)} as object key"),
            };
            var vk = new[] { "value", "v", "Value", "V" }.FirstOrDefault(o.ContainsKey);
            r[key] = vk == null ? null : o[vk];
        }
        return r;
    }

    private static bool Contains(object? a, object? b)
    {
        Shell.CheckStack();
        if (a is Dictionary<string, object?> oa && b is Dictionary<string, object?> ob)
        {
            return ob.All(p => oa.TryGetValue(p.Key, out var x) && Contains(x, p.Value));
        }

        if (a is List<object?> la && b is List<object?> lb)
        {
            return lb.All(y => la.Any(x => Contains(x, y)));
        }

        if (a is string sa && b is string sb)
        {
            return sa.Contains(sb, StringComparison.Ordinal);
        }

        if (TypeName(a) == TypeName(b))
        {
            return Compare(a, b) == 0;
        }

        throw new JqError($"{ErrType(a)} and {ErrType(b)} cannot have their containment checked");
    }

    private static double Length(object? v) => v switch
    {
        null => 0,
        bool => throw new JqError($"{ErrType(v)} has no length"),
        double d => Math.Abs(d),
        string s => s.Length,
        List<object?> l => l.Count,
        Dictionary<string, object?> o => o.Count,
        _ => 0,
    };

    private static List<object?> Keys(object? v, bool sort = true) => v switch
    {
        Dictionary<string, object?> o => (sort ? o.Keys.OrderBy(k => k, StringComparer.Ordinal) : o.Keys.AsEnumerable()).Select(k => (object?)k).ToList(),
        List<object?> l => Enumerable.Range(0, l.Count).Select(i => (object?)(double)i).ToList(),
        _ => throw new JqError($"{ErrType(v)} has no keys"),
    };

    private static object? Add(object? v)
    {
        object? acc = null;
        foreach (var x in v == null ? [] : Iterate(v))
        {
            acc = Arith("+", acc, x);
        }

        return acc;
    }

    private static List<object?> Flatten(object? v, double depth = 1e9)
    {
        Shell.CheckStack();
        if (v is not List<object?> l)
        {
            throw new JqError($"Cannot iterate over {TypeName(v)}");
        }

        if (depth < 0)
        {
            throw new JqError("flatten depth must not be negative");
        }

        var r = new List<object?>();
        foreach (var x in l)
        {
            if (x is List<object?> && depth > 0)
            {
                r.AddRange(Flatten(x, depth - 1));
            }
            else
            {
                r.Add(x);
            }
        }

        return r;
    }

    private static readonly Regex s_numberText = new(@"^\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?\s*$");

    private static double ToNumber(object? v) => v switch
    {
        double d => d,
        string s when s_numberText.IsMatch(s) => double.Parse(s.Trim(), NumberStyles.Float, s_inv),
        string s => throw new JqError($"Cannot parse '{s}' as JSON"),
        _ => throw new JqError($"{ErrType(v)} cannot be parsed as a number"),
    };

    private static List<object?> Sorted(object? v) =>
        v is List<object?> l ? SortedBy(l, x => x) : throw new JqError($"{ErrType(v)} cannot be sorted, as it is not an array");

    private static List<object?> Unique(List<object?> sorted) => sorted.Where((x, i) => i == 0 || Compare(sorted[i - 1], x) != 0).ToList();

    private static string StringArg(string what, object? v) => v as string ?? throw new JqError($"{ErrType(v)} cannot be {what}");
    private static double NumberArg(object? v) => v is double d ? d : throw new JqError($"{ErrType(v)} number required");

    private static string AsciiCase(string s, bool upper) =>
        string.Concat(s.Select(c => upper ? (c is >= 'a' and <= 'z' ? (char)(c - 32) : c) : (c is >= 'A' and <= 'Z' ? (char)(c + 32) : c)));

    private static string ToDate(object? v)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds((long)Math.Floor(NumberArg(v))).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", s_inv); }
        catch (ArgumentOutOfRangeException) { throw new JqError($"{ErrType(v)} is out of range for a date"); }
    }

    private static double FromDate(object? v)
    {
        var s = StringArg("parsed as a date", v);
        if (!DateTime.TryParseExact(s, "yyyy-MM-dd'T'HH:mm:ss'Z'", s_inv, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
        {
            throw new JqError($"date \"{s}\" does not match format \"%Y-%m-%dT%H:%M:%SZ\"");
        }

        return new DateTimeOffset(t, TimeSpan.Zero).ToUnixTimeSeconds();
    }

    private static object? FromJson(object? v)
    {
        var s = StringArg("parsed as JSON", v);
        List<object?> values;
        try { values = ParseStream(s); }
        catch (ShellException) { throw new JqError($"{s} (while parsing '{s}')"); }
        if (values.Count != 1)
        {
            throw new JqError($"Unexpected extra JSON values (while parsing '{s}')");
        }

        return values[0];
    }

    private static double Round(double x) => x >= 0 ? Math.Floor(x + 0.5) : -Math.Floor(-x + 0.5);

    private static Func<object?, IEnumerable<object?>> MathFn(Func<double, double> fn) => v => [fn(NumberArg(v))];

    private static readonly Dictionary<string, Func<object?, IEnumerable<object?>>> s_builtins0 = new()
    {
        ["length"] = v => [Length(v)],
        ["utf8bytelength"] = v => [(double)Encoding.UTF8.GetByteCount(StringArg("measured in UTF-8 bytes", v))],
        ["not"] = v => [!Truthy(v)],
        ["keys"] = v => [Keys(v)],
        ["keys_unsorted"] = v => [Keys(v, sort: false)],
        ["values"] = v => v != null ? [v] : [],
        ["to_entries"] = v => [ToEntries(v)],
        ["from_entries"] = v => [FromEntries(v)],
        ["add"] = v => [Add(v)],
        ["any"] = v => [Iterate(v).Any(Truthy)],
        ["all"] = v => [Iterate(v).All(Truthy)],
        ["flatten"] = v => [Flatten(v)],
        ["floor"] = MathFn(Math.Floor),
        ["ceil"] = MathFn(Math.Ceiling),
        ["round"] = MathFn(Round),
        ["sqrt"] = MathFn(Math.Sqrt),
        ["fabs"] = MathFn(Math.Abs),
        ["abs"] = MathFn(Math.Abs),
        ["tostring"] = v => [ToStr(v)],
        ["tonumber"] = v => [ToNumber(v)],
        ["tojson"] = v => [Dump(v)],
        ["fromjson"] = v => [FromJson(v)],
        ["type"] = v => [TypeName(v)],
        ["infinite"] = _ => [double.PositiveInfinity],
        ["nan"] = _ => [double.NaN],
        ["isinfinite"] = v => [double.IsInfinity(NumberArg(v))],
        ["isnan"] = v => [double.IsNaN(NumberArg(v))],
        ["isnormal"] = v => [double.IsFinite(NumberArg(v)) && (double)v! != 0],
        ["sort"] = v => [Sorted(v)],
        ["unique"] = v => [Unique(Sorted(v))],
        ["reverse"] = v => [v switch
        {
            null => new List<object?>(),
            List<object?> l => Enumerable.Reverse(l).ToList(),
            string s => new string(s.Reverse().ToArray()),
            _ => throw new JqError($"Cannot reverse {ErrType(v)}"),
        }],
        ["min"] = v => [Sorted(v) is { Count: > 0 } l ? l[0] : null],
        ["max"] = v => [Sorted(v) is { Count: > 0 } l ? l[^1] : null],
        ["ascii_downcase"] = v => [AsciiCase(StringArg("lowercased", v), false)],
        ["ascii_upcase"] = v => [AsciiCase(StringArg("uppercased", v), true)],
        ["trim"] = v => [StringArg("trimmed", v).Trim(' ', '\t', '\n', '\r', '\f', '\v')],
        ["ltrim"] = v => [StringArg("trimmed", v).TrimStart(' ', '\t', '\n', '\r', '\f', '\v')],
        ["rtrim"] = v => [StringArg("trimmed", v).TrimEnd(' ', '\t', '\n', '\r', '\f', '\v')],
        ["explode"] = v => [StringArg("exploded", v).Select(c => (object?)(double)c).ToList()],
        ["implode"] = v => [string.Concat(Iterate(v).Select(c => (char)NumberArg(c)))],
        ["first"] = v => [Index(v, 0.0)],
        ["last"] = v => [Index(v, -1.0)],
        ["paths"] = v => AllPaths(v).ToList(),
        ["leaf_paths"] = v => AllPaths(v, leafOnly: true).ToList(),
        ["arrays"] = v => (v is List<object?>) ? [v] : [],
        ["objects"] = v => (v is Dictionary<string, object?>) ? [v] : [],
        ["iterables"] = v => (v is List<object?> or Dictionary<string, object?>) ? [v] : [],
        ["booleans"] = v => (v is bool) ? [v] : [],
        ["numbers"] = v => (v is double) ? [v] : [],
        ["strings"] = v => (v is string) ? [v] : [],
        ["nulls"] = v => v == null ? [v] : [],
        ["scalars"] = v => (v is not (List<object?> or Dictionary<string, object?>)) ? [v] : [],
        ["recurse"] = v => Recurse(v).ToList(),
        ["empty"] = _ => [],
        ["error"] = v => throw new JqError(v),
        ["now"] = _ => [new DateTimeOffset(s_now).ToUnixTimeMilliseconds() / 1000.0],
        ["todate"] = v => [ToDate(v)],
        ["todateiso8601"] = v => [ToDate(v)],
        ["fromdate"] = v => [FromDate(v)],
        ["fromdateiso8601"] = v => [FromDate(v)],
        ["input_filename"] = _ => [null],
    };

    // ---------- interpreter ----------

    // The most nested calls of functions a filter defines. It is the same in every port, below any port's own stack limit.
    // shortcut: real jq recurses far deeper, and makes tail calls without limit; raise this with an explicit stack per port
    // if needed.
    private const int MaxDefDepth = 100;

    /// <summary>
    /// A def as its scope holds it, beside the $variables and keyed by name/arity. The scope holds the def too, so it can
    /// recurse.
    /// </summary>
    private sealed record Fn(List<string> Params, Node Body, Dictionary<string, object?> Scope);

    /// <summary>
    /// A filter argument, which runs in the scope where it was written.
    /// </summary>
    private sealed record Closure(Node Body, Dictionary<string, object?> Scope);

    private sealed class Interpreter(IReadOnlyDictionary<string, string> env, CallBudget budget, CancellationToken ct)
    {
        private int _depth; // The def calls in progress.

        private static Dictionary<string, object?> Define(DefN d, Dictionary<string, object?> vs)
        {
            var scope = new Dictionary<string, object?>(vs);
            scope[d.Key] = new Fn(d.Params, d.Body, scope);
            return scope;
        }

        /// <summary>
        /// Calls a def. Filter parameters are closures over the caller's scope, and $parameters bind each value in turn.
        /// <paramref name="run"/> is <c>Ev</c>, or <c>Paths</c> for a call used as a path expression.
        /// </summary>
        private IEnumerable<T> Defined<T>(Fn fn, List<Node> args, object? v, Dictionary<string, object?> vs, Func<Node, object?, Dictionary<string, object?>, IEnumerable<T>> run)
        {
            if (this._depth >= MaxDefDepth)
            {
                throw new JqError($"recursion too deep (more than {MaxDefDepth} nested function calls)");
            }

            var call = new Dictionary<string, object?>(fn.Scope);
            var values = new List<(string Name, Node Arg)>();
            for (int i = 0; i < fn.Params.Count; i++)
            {
                if (fn.Params[i].StartsWith('$'))
                {
                    values.Add((fn.Params[i][1..], args[i]));
                }
                else
                {
                    call[$"{fn.Params[i]}/0"] = new Closure(args[i], vs);
                }
            }

            return BindArgs(0, call);

            IEnumerable<T> BindArgs(int i, Dictionary<string, object?> scope)
            {
                if (i == values.Count)
                {
                    // Count only while the body runs, since a body paused after a yield is not on the stack.
                    using var it = run(fn.Body, v, scope).GetEnumerator();
                    while (true)
                    {
                        this._depth++;
                        try
                        {
                            if (!it.MoveNext())
                            {
                                yield break;
                            }
                        }
                        finally { this._depth--; }
                        yield return it.Current;
                    }
                }
                foreach (var x in this.Ev(values[i].Arg, v, vs))
                {
                    var inner = new Dictionary<string, object?>(scope) { [values[i].Name] = x, [$"{values[i].Name}/0"] = new Closure(new Lit(x), []) };
                    foreach (var y in BindArgs(i + 1, inner))
                    {
                        yield return y;
                    }
                }
            }
        }

        private static Dictionary<string, object?> With(Dictionary<string, object?> vs, string name, object? value) => new(vs) { [name] = value };

        private Dictionary<string, object?> EnvObject() => env.ToDictionary(p => p.Key, p => (object?)p.Value);

        private long _steps; // This run's own steps: other commands' don't count against its limit.

        /// <summary>
        /// Stops endless generators (<c>range(1e10)</c>, <c>recurse</c> without a base case) and runaway nesting.
        /// </summary>
        private void Step()
        {
            budget.Step(ct); // The call's time limit, or `timeout`.
            if (++this._steps > MaxSteps)
            {
                throw new JqError("too many steps (possible infinite loop)");
            }

            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        }

        /// <summary>
        /// Yields every output of <paramref name="node"/> applied to the input <paramref name="v"/>; <paramref name="vs"/> holds
        /// the bound $variables.
        /// </summary>
        public IEnumerable<object?> Ev(Node node, object? v, Dictionary<string, object?> vs)
        {
            this.Step();
            switch (node)
            {
                case Identity: yield return v; break;
                case Lit l: yield return l.Value; break;
                case PipeN p:
                    foreach (var x in this.Ev(p.L, v, vs))
                    {
                        foreach (var y in this.Ev(p.R, x, vs))
                        {
                            yield return y;
                        }
                    }

                    break;
                case CommaN c:
                    foreach (var x in this.Ev(c.L, v, vs))
                    {
                        yield return x;
                    }

                    foreach (var x in this.Ev(c.R, v, vs))
                    {
                        yield return x;
                    }

                    break;
                case IndexN ix:
                    foreach (var t in this.Ev(ix.Target, v, vs))
                    {
                        foreach (var k in this.Ev(ix.Key, v, vs))
                        {
                            yield return Index(t, k);
                        }
                    }

                    break;
                case SliceN s:
                    foreach (var t in this.Ev(s.Target, v, vs))
                    {
                        foreach (var lo in s.Lo == null ? new object?[] { null } : this.Ev(s.Lo, v, vs))
                        {
                            foreach (var hi in s.Hi == null ? new object?[] { null } : this.Ev(s.Hi, v, vs))
                            {
                                yield return Slice(t, lo, hi);
                            }
                        }
                    }

                    break;
                case IterateN it:
                    foreach (var t in this.Ev(it.Target, v, vs))
                    {
                        foreach (var x in Iterate(t))
                        {
                            yield return x;
                        }
                    }

                    break;
                case ArrayN a: yield return a.Body == null ? new List<object?>() : this.Ev(a.Body, v, vs).ToList(); break;
                case ObjectN o:
                    foreach (var x in this.ObjectEv(o.Entries, 0, new Dictionary<string, object?>(), v, vs))
                    {
                        yield return x;
                    }

                    break;
                case StringN s:
                    foreach (var x in this.StringEv(s.Parts, 0, "", v, vs, s.Fmt))
                    {
                        yield return x;
                    }

                    break;
                case FormatN f: yield return Format(f.Name, v); break;
                case NegN n:
                    foreach (var x in this.Ev(n.X, v, vs))
                    {
                        yield return x is double d ? -d : throw new JqError($"{ErrType(x)} cannot be negated");
                    }

                    break;
                case BinOp b:
                    foreach (var r in this.Ev(b.R, v, vs))
                    {
                        foreach (var l in this.Ev(b.L, v, vs))
                        {
                            if (b.Op is "+" or "-" or "*" or "/" or "%") { yield return Arith(b.Op, l, r); continue; }
                            int c = Compare(l, r);
                            yield return b.Op switch { "==" => c == 0, "!=" => c != 0, "<" => c < 0, "<=" => c <= 0, ">" => c > 0, _ => c >= 0 };
                        }
                    }

                    break;
                case AndN or OrN:
                {
                    bool isOr = node is OrN;
                    var (left, right) = node is AndN an ? (an.L, an.R) : (((OrN)node).L, ((OrN)node).R);
                    foreach (var a in this.Ev(left, v, vs))
                    {
                        if (Truthy(a) == isOr) { yield return isOr; continue; }
                        foreach (var b2 in this.Ev(right, v, vs))
                        {
                            yield return Truthy(b2);
                        }
                    }
                    break;
                }
                case AltN alt:
                {
                    bool found = false;
                    using (var e = this.Ev(alt.L, v, vs).GetEnumerator())
                    {
                        while (true)
                        {
                            object? cur;
                            try
                            {
                                if (!e.MoveNext())
                                {
                                    break;
                                }

                                cur = e.Current;
                            }
                            catch (JqError) { break; }
                            if (Truthy(cur)) { found = true; yield return cur; }
                        }
                    }

                    if (!found)
                    {
                        foreach (var x in this.Ev(alt.R, v, vs))
                        {
                            yield return x;
                        }
                    }

                    break;
                }
                case IfN i:
                    foreach (var c in this.Ev(i.Cond, v, vs))
                    {
                        if (Truthy(c))
                        {
                            foreach (var x in this.Ev(i.Then, v, vs))
                            {
                                yield return x;
                            }
                        }
                        else if (i.Else == null)
                        {
                            yield return v;
                        }
                        else
                        {
                            foreach (var x in this.Ev(i.Else, v, vs))
                            {
                                yield return x;
                            }
                        }
                    }
                    break;
                case TryN t:
                {
                    JqError? caught = null;
                    using (var e = this.Ev(t.Body, v, vs).GetEnumerator())
                    {
                        while (true)
                        {
                            object? cur;
                            try
                            {
                                if (!e.MoveNext())
                                {
                                    break;
                                }

                                cur = e.Current;
                            }
                            catch (JqError err) { caught = err; break; }
                            yield return cur;
                        }
                    }

                    if (caught != null && t.Handler != null)
                    {
                        foreach (var x in this.Ev(t.Handler, caught.Value, vs))
                        {
                            yield return x;
                        }
                    }

                    break;
                }
                case VarN vn:
                    if (vs.TryGetValue(vn.Name, out var val))
                    {
                        yield return val;
                    }
                    else if (vn.Name == "ENV")
                    {
                        yield return this.EnvObject();
                    }
                    else
                    {
                        throw new JqError($"${vn.Name} is not defined");
                    }

                    break;
                case AsN a:
                    foreach (var x in this.Ev(a.Source, v, vs))
                    {
                        foreach (var bound in this.Bind(a.Pattern, x, vs))
                        {
                            foreach (var y in this.Ev(a.Body, v, bound))
                            {
                                yield return y;
                            }
                        }
                    }

                    break;
                case ReduceN r:
                    foreach (var init in this.Ev(r.Init, v, vs))
                    {
                        var acc = init;
                        foreach (var x in this.Ev(r.Source, v, vs))
                        {
                            foreach (var bound in this.Bind(r.Pattern, x, vs))
                            {
                                var results = this.Ev(r.Update, acc, bound).ToList();
                                acc = results.Count > 0 ? results[^1] : null;
                            }
                        }

                        yield return acc;
                    }
                    break;
                case ForeachN f:
                    foreach (var init in this.Ev(f.Init, v, vs))
                    {
                        var acc = init;
                        foreach (var x in this.Ev(f.Source, v, vs))
                        {
                            foreach (var bound in this.Bind(f.Pattern, x, vs))
                            {
                                foreach (var next in this.Ev(f.Update, acc, bound))
                                {
                                    acc = next;
                                    if (f.Extract == null)
                                    {
                                        yield return acc;
                                    }
                                    else
                                    {
                                        foreach (var y in this.Ev(f.Extract, acc, bound))
                                        {
                                            yield return y;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    break;
                case AssignN asg:
                    foreach (var x in this.Assign(asg.Op, asg.L, asg.R, v, vs))
                    {
                        yield return x;
                    }

                    break;
                case DefN d:
                    foreach (var x in this.Ev(d.Rest, v, Define(d, vs)))
                    {
                        yield return x;
                    }

                    break;
                case CallN dc when vs.TryGetValue($"{dc.Name}/{dc.Args.Count}", out var f):
                    foreach (var x in f is Closure cl ? this.Ev(cl.Body, v, cl.Scope) : this.Defined((Fn)f!, dc.Args, v, vs, this.Ev))
                    {
                        yield return x;
                    }

                    break;
                case CallN call:
                    foreach (var x in this.Call(call.Name, call.Args, v, vs))
                    {
                        yield return x;
                    }

                    break;
            }
        }

        private IEnumerable<object?> ObjectEv(List<(Node Key, Node Value)> entries, int i, Dictionary<string, object?> acc, object? v, Dictionary<string, object?> vs)
        {
            if (i == entries.Count) { yield return new Dictionary<string, object?>(acc); yield break; }
            foreach (var k in this.Ev(entries[i].Key, v, vs))
            {
                if (k is not string key)
                {
                    throw new JqError("Object keys must be strings");
                }

                foreach (var val in this.Ev(entries[i].Value, v, vs))
                {
                    foreach (var x in this.ObjectEv(entries, i + 1, new Dictionary<string, object?>(acc) { [key] = val }, v, vs))
                    {
                        yield return x;
                    }
                }
            }
        }

        private IEnumerable<object?> StringEv(List<object> parts, int i, string acc, object? v, Dictionary<string, object?> vs, string? fmt)
        {
            if (i == parts.Count) { yield return acc; yield break; }
            if (parts[i] is string s)
            {
                foreach (var x in this.StringEv(parts, i + 1, acc + s, v, vs, fmt))
                {
                    yield return x;
                }

                yield break;
            }
            foreach (var x in this.Ev((Node)parts[i], v, vs))
            {
                foreach (var y in this.StringEv(parts, i + 1, acc + (fmt != null ? Format(fmt, x) : ToStr(x)), v, vs, fmt))
                {
                    yield return y;
                }
            }
        }

        private IEnumerable<Dictionary<string, object?>> Bind(Pat pattern, object? value, Dictionary<string, object?> vs)
        {
            switch (pattern)
            {
                case VarPat p: return [With(vs, p.Name, value)];
                case ArrayPat a:
                {
                    if (value != null && value is not List<object?>)
                    {
                        throw new JqError($"Cannot index {TypeName(value)} with number");
                    }

                    IEnumerable<Dictionary<string, object?>> results = [vs];
                    for (int i = 0; i < a.Items.Count; i++)
                    {
                        var item = Index(value, (double)i);
                        var sub = a.Items[i];
                        results = results.SelectMany(r => this.Bind(sub, item, r)).ToList();
                    }
                    return results;
                }
                default:
                {
                    IEnumerable<Dictionary<string, object?>> results = [vs];
                    foreach (var (keyNode, sub) in ((ObjectPat)pattern).Entries)
                    {
                        results = results.SelectMany(r => this.Ev(keyNode, value, r).SelectMany(k => this.Bind(sub, Index(value, k), r))).ToList();
                    }

                    return results;
                }
            }
        }

        // -- paths: (path, value) pairs for the left side of =, |=, del() and path(). --

        private static List<object?> Append(List<object?> p, object? k) => new(p) { k };

        public IEnumerable<(List<object?> Path, object? Value)> Paths(Node node, object? v, Dictionary<string, object?> vs)
        {
            switch (node)
            {
                case Identity: yield return (new List<object?>(), v); break;
                case PipeN p:
                    foreach (var (pp, x) in this.Paths(p.L, v, vs))
                    {
                        foreach (var (qp, y) in this.Paths(p.R, x, vs))
                        {
                            yield return (pp.Concat(qp).ToList(), y);
                        }
                    }

                    break;
                case CommaN c:
                    foreach (var r in this.Paths(c.L, v, vs))
                    {
                        yield return r;
                    }

                    foreach (var r in this.Paths(c.R, v, vs))
                    {
                        yield return r;
                    }

                    break;
                case IndexN ix:
                    foreach (var (pp, t) in this.Paths(ix.Target, v, vs))
                    {
                        foreach (var k in this.Ev(ix.Key, v, vs))
                        {
                            yield return (Append(pp, k), Index(t, k));
                        }
                    }

                    break;
                case SliceN s:
                    foreach (var (pp, t) in this.Paths(s.Target, v, vs))
                    {
                        foreach (var lo in s.Lo == null ? new object?[] { null } : this.Ev(s.Lo, v, vs))
                        {
                            foreach (var hi in s.Hi == null ? new object?[] { null } : this.Ev(s.Hi, v, vs))
                            {
                                yield return (Append(pp, new Dictionary<string, object?> { ["start"] = lo, ["end"] = hi }), Slice(t, lo, hi));
                            }
                        }
                    }

                    break;
                case IterateN it:
                    foreach (var (pp, t) in this.Paths(it.Target, v, vs))
                    {
                        if (t is Dictionary<string, object?> o)
                        {
                            foreach (var (k, x) in o.ToList())
                            {
                                yield return (Append(pp, k), x);
                            }
                        }
                        else
                        {
                            var items = Iterate(t);
                            for (int i = 0; i < items.Count; i++)
                            {
                                yield return (Append(pp, (double)i), items[i]);
                            }
                        }
                    }
                    break;
                case IfN i:
                    foreach (var c in this.Ev(i.Cond, v, vs))
                    {
                        if (Truthy(c))
                        {
                            foreach (var r in this.Paths(i.Then, v, vs))
                            {
                                yield return r;
                            }
                        }
                        else if (i.Else == null)
                        {
                            yield return (new List<object?>(), v);
                        }
                        else
                        {
                            foreach (var r in this.Paths(i.Else, v, vs))
                            {
                                yield return r;
                            }
                        }
                    }
                    break;
                case AltN alt:
                {
                    bool found = false;
                    using (var e = this.Paths(alt.L, v, vs).GetEnumerator())
                    {
                        while (true)
                        {
                            (List<object?>, object?) cur;
                            try
                            {
                                if (!e.MoveNext())
                                {
                                    break;
                                }

                                cur = e.Current;
                            }
                            catch (JqError) { break; }
                            if (Truthy(cur.Item2)) { found = true; yield return cur; }
                        }
                    }

                    if (!found)
                    {
                        foreach (var r in this.Paths(alt.R, v, vs))
                        {
                            yield return r;
                        }
                    }

                    break;
                }
                case TryN t:
                    using (var e = this.Paths(t.Body, v, vs).GetEnumerator())
                    {
                        while (true)
                        {
                            (List<object?>, object?) cur;
                            try
                            {
                                if (!e.MoveNext())
                                {
                                    break;
                                }

                                cur = e.Current;
                            }
                            catch (JqError) { break; }
                            yield return cur;
                        }
                    }

                    break;
                case AsN a:
                    foreach (var x in this.Ev(a.Source, v, vs))
                    {
                        foreach (var bound in this.Bind(a.Pattern, x, vs))
                        {
                            foreach (var r in this.Paths(a.Body, v, bound))
                            {
                                yield return r;
                            }
                        }
                    }

                    break;
                case DefN d:
                    foreach (var r in this.Paths(d.Rest, v, Define(d, vs)))
                    {
                        yield return r;
                    }

                    break;
                case CallN dc when vs.TryGetValue($"{dc.Name}/{dc.Args.Count}", out var f):
                    foreach (var r in f is Closure cl ? this.Paths(cl.Body, v, cl.Scope) : this.Defined((Fn)f!, dc.Args, v, vs, this.Paths))
                    {
                        yield return r;
                    }

                    break;
                case CallN { Name: "empty", Args.Count: 0 }: break;
                case CallN { Name: "select", Args.Count: 1 } sel:
                    foreach (var c in this.Ev(sel.Args[0], v, vs))
                    {
                        if (Truthy(c))
                        {
                            yield return (new List<object?>(), v);
                        }
                    }

                    break;
                case CallN { Name: "recurse", Args.Count: 0 }:
                    yield return (new List<object?>(), v);
                    foreach (var p in AllPaths(v).ToList())
                    {
                        yield return (p, GetPath(v, p));
                    }

                    break;
                case CallN { Name: "first" or "last", Args.Count: 0 } fl:
                {
                    double k = fl.Name == "first" ? 0 : -1;
                    yield return (new List<object?> { k }, Index(v, k));
                    break;
                }
                case CallN { Name: "getpath", Args.Count: 1 } gp:
                    foreach (var p in this.Ev(gp.Args[0], v, vs))
                    {
                        yield return (new List<object?>((List<object?>)p!), GetPath(v, p));
                    }

                    break;
                case CallN { Name: "first" or "last", Args.Count: 1 } fl1:
                {
                    var found = this.Paths(fl1.Args[0], v, vs).ToList();
                    if (found.Count > 0)
                    {
                        yield return fl1.Name == "first" ? found[0] : found[^1];
                    }

                    break;
                }
                case CallN { Name: "paths" or "leaf_paths", Args.Count: 0 } ps:
                    foreach (var p in AllPaths(v, ps.Name == "leaf_paths").ToList())
                    {
                        yield return (p, GetPath(v, p));
                    }

                    break;
                case CallN other: throw new JqError($"Invalid path expression with result {other.Name}");
                default: throw new JqError("Invalid path expression");
            }
        }

        private IEnumerable<object?> Assign(string op, Node lhs, Node rhs, object? v, Dictionary<string, object?> vs)
        {
            if (op == "|=")
            {
                var output = v;
                foreach (var (p, _) in this.Paths(lhs, v, vs).ToList())
                {
                    var results = this.Ev(rhs, GetPath(output, p), vs).Take(1).ToList();
                    output = results.Count > 0 ? SetPath(output, p, results[0]) : DelPath(output, p);
                }
                yield return output;
                yield break;
            }
            foreach (var value in this.Ev(rhs, v, vs))
            {
                var output = v;
                foreach (var (p, _) in this.Paths(lhs, v, vs).ToList())
                {
                    object? next;
                    if (op == "=")
                    {
                        next = value;
                    }
                    else if (op == "//=") { var cur = GetPath(output, p); next = Truthy(cur) ? cur : value; }
                    else
                    {
                        next = Arith(op[..1], GetPath(output, p), value);
                    }

                    output = SetPath(output, p, next);
                }
                yield return output;
            }
        }

        private List<List<object?>> Cartesian(List<Node> args, object? v, Dictionary<string, object?> vs)
        {
            var results = new List<List<object?>> { new() };
            foreach (var node in args)
            {
                results = results.SelectMany(r => this.Ev(node, v, vs).Select(x => new List<object?>(r) { x })).ToList();
            }

            return results;
        }

        private static readonly HashSet<string> s_regexFns = ["test", "match", "capture", "scan", "split", "splits", "sub", "gsub"];

        private IEnumerable<object?> Call(string name, List<Node> a, object? v, Dictionary<string, object?> vs)
        {
            int n = a.Count;
            if (n == 0 && s_builtins0.TryGetValue(name, out var fn)) { foreach (var x in fn(v)) { yield return x; } yield break; }
            if (n == 0 && name == "env") { yield return this.EnvObject(); yield break; }
            var key = $"{name}/{n}";
            switch (key)
            {
                case "select/1":
                    foreach (var c in this.Ev(a[0], v, vs))
                    {
                        if (Truthy(c))
                        {
                            yield return v;
                        }
                    }

                    yield break;
                case "map/1":
                    yield return Iterate(v).SelectMany(x => this.Ev(a[0], x, vs)).ToList();
                    yield break;
                case "map_values/1":
                    if (v is Dictionary<string, object?> mo)
                    {
                        var r = new Dictionary<string, object?>();
                        foreach (var (k, x) in mo)
                        {
                            if (this.Ev(a[0], x, vs).Take(1).ToList() is [var first])
                            {
                                r[k] = first;
                            }
                        }

                        yield return r;
                    }
                    else
                    {
                        yield return Iterate(v).SelectMany(x => this.Ev(a[0], x, vs).Take(1)).ToList();
                    }

                    yield break;
                case "sort_by/1" or "group_by/1" or "unique_by/1" or "min_by/1" or "max_by/1":
                {
                    if (v is not List<object?> list)
                    {
                        throw new JqError($"Cannot index {TypeName(v)} with number");
                    }

                    var keyed = SortedBy(list.Select(x => (Key: (object?)this.Ev(a[0], x, vs).ToList(), Value: x)), kx => kx.Key);
                    if (name == "sort_by")
                    {
                        yield return keyed.Select(kx => kx.Value).ToList();
                    }
                    else if (name is "min_by" or "max_by")
                    {
                        yield return keyed.Count == 0 ? null : name == "min_by" ? keyed[0].Value : keyed[^1].Value;
                    }
                    else
                    {
                        var groups = new List<(object? Key, List<object?> Items)>();
                        foreach (var (k, x) in keyed)
                        {
                            if (groups.Count > 0 && Compare(groups[^1].Key, k) == 0)
                            {
                                groups[^1].Items.Add(x);
                            }
                            else
                            {
                                groups.Add((k, [x]));
                            }
                        }

                        yield return name == "group_by" ? groups.Select(g => (object?)g.Items).ToList() : groups.Select(g => g.Items[0]).ToList();
                    }
                    yield break;
                }
                case "with_entries/1":
                    yield return FromEntries(ToEntries(v).SelectMany(e => this.Ev(a[0], e, vs)).ToList());
                    yield break;
                case "has/1":
                    foreach (var k in this.Ev(a[0], v, vs))
                    {
                        if (v is Dictionary<string, object?> ho && k is string hk)
                        {
                            yield return ho.ContainsKey(hk);
                        }
                        else if (v is List<object?> hl && k is double hd)
                        {
                            yield return hd >= 0 && hd < hl.Count;
                        }
                        else
                        {
                            throw new JqError($"Cannot check whether {TypeName(v)} has a {TypeName(k)} key");
                        }
                    }
                    yield break;
                case "in/1":
                    foreach (var o in this.Ev(a[0], v, vs))
                    {
                        foreach (var x in this.Call("has", [new Lit(v)], o, vs))
                        {
                            yield return x;
                        }
                    }

                    yield break;
                case "contains/1" or "inside/1":
                    foreach (var x in this.Ev(a[0], v, vs))
                    {
                        yield return name == "contains" ? Contains(v, x) : Contains(x, v);
                    }

                    yield break;
                case "startswith/1" or "endswith/1":
                    foreach (var x in this.Ev(a[0], v, vs))
                    {
                        if (v is not string s || x is not string t)
                        {
                            throw new JqError($"{name}() requires string inputs");
                        }

                        yield return name == "startswith" ? s.StartsWith(t, StringComparison.Ordinal) : s.EndsWith(t, StringComparison.Ordinal);
                    }
                    yield break;
                case "ltrimstr/1" or "rtrimstr/1":
                    foreach (var x in this.Ev(a[0], v, vs))
                    {
                        if (v is string s && x is string t && t.Length > 0 && (name == "ltrimstr" ? s.StartsWith(t, StringComparison.Ordinal) : s.EndsWith(t, StringComparison.Ordinal)))
                        {
                            yield return name == "ltrimstr" ? s[t.Length..] : s[..^t.Length];
                        }
                        else
                        {
                            yield return v;
                        }
                    }
                    yield break;
                case "join/1":
                    foreach (var sep in this.Ev(a[0], v, vs))
                    {
                        var parts = Iterate(v).Select(x => x switch
                        {
                            List<object?> or Dictionary<string, object?> => throw new JqError($"Cannot join with {TypeName(x)}"),
                            null => "",
                            _ => ToStr(x),
                        }).ToList();
                        if (parts.Count > 0 && sep is not string)
                        {
                            throw new JqError($"{ErrType(sep)} and string cannot be added");
                        }

                        yield return string.Join(sep as string ?? "", parts);
                    }
                    yield break;
                case "split/1":
                    foreach (var sep in this.Ev(a[0], v, vs))
                    {
                        if (v is not string s || sep is not string t)
                        {
                            throw new JqError("split input and separator must be strings");
                        }

                        yield return SplitString(s, t);
                    }
                    yield break;
                case "index/1" or "rindex/1" or "indices/1":
                    foreach (var x in this.Ev(a[0], v, vs))
                    {
                        var found = Indices(v, x) as List<object?>;
                        if (name == "indices")
                        {
                            yield return found;
                        }
                        else
                        {
                            yield return found is { Count: > 0 } ? (name == "index" ? found[0] : found[^1]) : null;
                        }
                    }
                    yield break;
                case "range/1" or "range/2" or "range/3":
                    foreach (var bounds in this.Cartesian(a, v, vs))
                    {
                        if (bounds.Any(b => b is not double))
                        {
                            throw new JqError("Range bounds must be numeric");
                        }

                        double lo = n == 1 ? 0 : (double)bounds[0]!, hi = n == 1 ? (double)bounds[0]! : (double)bounds[1]!, step = n == 3 ? (double)bounds[2]! : 1;
                        for (long count = 0; (step > 0 && lo + count * step < hi) || (step < 0 && lo + count * step > hi); count++) { this.Step(); yield return lo + count * step; }
                    }
                    yield break;
                case "first/1":
                    foreach (var x in this.Ev(a[0], v, vs)) { yield return x; break; }
                    yield break;
                case "last/1":
                {
                    object? last = null;
                    bool any = false;
                    foreach (var x in this.Ev(a[0], v, vs)) { last = x; any = true; }
                    if (any)
                    {
                        yield return last;
                    }

                    yield break;
                }
                case "nth/1":
                    foreach (var k in this.Ev(a[0], v, vs))
                    {
                        yield return Index(v, k);
                    }

                    yield break;
                case "nth/2":
                    foreach (var k in this.Ev(a[0], v, vs))
                    {
                        if (k is not double nd || nd < 0)
                        {
                            throw new JqError("Out of bounds negative array index");
                        }

                        int idx = 0;
                        foreach (var x in this.Ev(a[1], v, vs)) { if (idx++ == (int)nd) { yield return x; break; } }
                    }
                    yield break;
                case "limit/2":
                    foreach (var k in this.Ev(a[0], v, vs))
                    {
                        if (k is not double max)
                        {
                            throw new JqError("Invalid limit: must be a number");
                        }

                        if (max <= 0)
                        {
                            continue;
                        }

                        int taken = 0;
                        foreach (var x in this.Ev(a[1], v, vs))
                        {
                            yield return x; if (++taken >= max)
                            {
                                break;
                            }
                        }
                    }
                    yield break;
                case "any/1" or "all/1":
                {
                    var vals = Iterate(v).SelectMany(x => this.Ev(a[0], x, vs)).Select(Truthy).ToList();
                    yield return name == "any" ? vals.Any(b => b) : vals.All(b => b);
                    yield break;
                }
                case "any/2" or "all/2":
                {
                    var vals = this.Ev(a[0], v, vs).SelectMany(x => this.Ev(a[1], x, vs)).Select(Truthy).ToList();
                    yield return name == "any" ? vals.Any(b => b) : vals.All(b => b);
                    yield break;
                }
                case "IN/1" or "IN/2":
                    foreach (var x in n == 1 ? new[] { v } : this.Ev(a[0], v, vs))
                    {
                        yield return this.Ev(a[^1], v, vs).Any(y => Compare(x, y) == 0);
                    }

                    yield break;
                case "isempty/1":
                    yield return !this.Ev(a[0], v, vs).Any();
                    yield break;
                case "recurse/1" or "recurse/2":
                {
                    IEnumerable<object?> Walk(object? x, int depth)
                    {
                        Shell.CheckStack();
                        if (depth > MaxDepth)
                        {
                            throw new JqError("recurse: too deep");
                        }

                        this.Step();
                        yield return x;
                        foreach (var y in this.Ev(a[0], x, vs))
                        {
                            if (n == 2 && !this.Ev(a[1], y, vs).Any(Truthy))
                            {
                                continue;
                            }

                            foreach (var z in Walk(y, depth + 1))
                            {
                                yield return z;
                            }
                        }
                    }
                    foreach (var x in Walk(v, 0))
                    {
                        yield return x;
                    }

                    yield break;
                }
                case "walk/1":
                {
                    object? Walk(object? x)
                    {
                        Shell.CheckStack();
                        if (x is List<object?> wl)
                        {
                            x = wl.Select(Walk).ToList();
                        }
                        else if (x is Dictionary<string, object?> wo)
                        {
                            x = wo.ToDictionary(p => p.Key, p => Walk(p.Value));
                        }

                        var r = this.Ev(a[0], x, vs).Take(1).ToList();
                        return r.Count > 0 ? r[0] : null;
                    }
                    yield return Walk(v);
                    yield break;
                }
                case "until/2" or "while/2" or "repeat/1":
                {
                    var x = v;
                    for (int count = 1; ; count++)
                    {
                        if (count > 100_000)
                        {
                            throw new JqError($"{name}: too many iterations");
                        }

                        if (name != "repeat")
                        {
                            bool cond = this.Ev(a[0], x, vs).Any(Truthy);
                            if (name == "until" && cond) { yield return x; break; }
                            if (name == "while")
                            {
                                if (!cond)
                                {
                                    break;
                                }

                                yield return x;
                            }
                        }
                        else
                        {
                            yield return x;
                        }

                        var next = this.Ev(a[^1], x, vs).ToList();
                        if (next.Count == 0)
                        {
                            break;
                        }

                        x = next[^1];
                    }
                    yield break;
                }
                case "flatten/1":
                    foreach (var d in this.Ev(a[0], v, vs))
                    {
                        yield return Flatten(v, NumberArg(d));
                    }

                    yield break;
                case "path/1":
                    foreach (var (p, _) in this.Paths(a[0], v, vs))
                    {
                        yield return p;
                    }

                    yield break;
                case "paths/1":
                    foreach (var p in AllPaths(v).ToList())
                    {
                        if (this.Ev(a[0], GetPath(v, p), vs).Any(Truthy))
                        {
                            yield return p;
                        }
                    }

                    yield break;
                case "del/1":
                    yield return DelPaths(v, this.Paths(a[0], v, vs).Select(p => (object?)p.Path).ToList());
                    yield break;
                case "delpaths/1":
                    foreach (var ps in this.Ev(a[0], v, vs))
                    {
                        yield return DelPaths(v, Iterate(ps));
                    }

                    yield break;
                case "getpath/1":
                    foreach (var p in this.Ev(a[0], v, vs))
                    {
                        yield return GetPath(v, p);
                    }

                    yield break;
                case "setpath/2":
                    foreach (var p in this.Ev(a[0], v, vs))
                    {
                        foreach (var x in this.Ev(a[1], v, vs))
                        {
                            yield return SetPath(v, p, x);
                        }
                    }

                    yield break;
                case "error/1":
                    foreach (var msg in this.Ev(a[0], v, vs))
                    {
                        throw new JqError(msg);
                    }

                    yield break;
                case "debug/0" or "stderr/0":
                    yield return v;
                    yield break;
                case "input/0" or "inputs/0" or "input_line_number/0" or "tostream/0" or "fromstream/1" or "min_by/0" or "max_by/0":
                    throw new JqError($"{key} is not supported");
            }
            if (s_regexFns.Contains(name) && (name is "sub" or "gsub" ? n is 2 or 3 : n is 1 or 2))
            {
                foreach (var x in this.RegexCall(name, a, v, vs))
                {
                    yield return x;
                }

                yield break;
            }
            throw new CompileError($"{key} is not defined");
        }

        private IEnumerable<object?> RegexCall(string name, List<Node> args, object? v, Dictionary<string, object?> vs)
        {
            if (v is not string s)
            {
                throw new JqError($"{ErrType(v)} cannot be matched, as it is not a string");
            }

            if (name is "sub" or "gsub")
            {
                foreach (var pattern in this.Ev(args[0], v, vs))
                {
                    foreach (var flags in args.Count < 3 ? new object?[] { null } : this.Ev(args[2], v, vs))
                    {
                        var (re, global) = MakeRegex(pattern, flags);
                        foreach (var x in this.Substitute(re, args[1], s, vs, global || name == "gsub"))
                        {
                            yield return x;
                        }
                    }
                }

                yield break;
            }
            foreach (var combo in this.Cartesian(args, v, vs))
            {
                var (re, global) = MakeRegex(combo[0], combo.Count > 1 ? combo[1] : null);
                switch (name)
                {
                    case "test": yield return re.IsMatch(s); break;
                    case "match":
                        foreach (var m in Matches(re, s, global))
                        {
                            yield return MatchObject(re, m);
                        }

                        break;
                    case "capture":
                        foreach (var m in Matches(re, s, global))
                        {
                            yield return NamedGroups(re).ToDictionary(g => g, g => m.Groups[g].Success ? (object?)m.Groups[g].Value : null);
                        }

                        break;
                    case "scan":
                        foreach (Match m in re.Matches(s))
                        {
                            yield return re.GetGroupNumbers().Length == 1 ? m.Value : re.GetGroupNumbers().Where(g => g > 0).Select(g => m.Groups[g].Success ? (object?)m.Groups[g].Value : null).ToList();
                        }

                        break;
                    default:
                        var pieces = new List<object?>();
                        int pos = 0;
                        foreach (Match m in re.Matches(s)) { pieces.Add(s[pos..m.Index]); pos = m.Index + m.Length; }
                        pieces.Add(s[pos..]);
                        if (name == "split")
                        {
                            yield return pieces;
                        }
                        else
                        {
                            foreach (var p in pieces)
                            {
                                yield return p;
                            }
                        }

                        break;
                }
            }
        }

        private IEnumerable<object?> Substitute(Regex re, Node replNode, string s, Dictionary<string, object?> vs, bool global)
        {
            var results = new List<string> { "" };
            int pos = 0;
            foreach (var m in Matches(re, s, global))
            {
                var captures = NamedGroups(re).ToDictionary(g => g, g => m.Groups[g].Success ? (object?)m.Groups[g].Value : null);
                var reps = this.Ev(replNode, captures, vs).ToList();
                foreach (var r in reps)
                {
                    if (r is not string)
                    {
                        throw new JqError($"{ErrType(r)} cannot be added to a string");
                    }
                }

                var prefix = s[pos..m.Index];
                results = results.SelectMany(acc => reps.Select(r => acc + prefix + (string)r!)).ToList();
                pos = m.Index + m.Length;
            }
            foreach (var acc in results)
            {
                yield return acc + s[pos..];
            }
        }
    }

    private static Node CompileFilter(string src)
    {
        try { return new Parser(src).Parse(); }
        catch (CompileError e) { throw new ShellException($"error: {e.Message}\njq: 1 compile error", 3); }
        catch (InsufficientExecutionStackException) { throw new ShellException("error: filter is nested too deeply\njq: 1 compile error", 3); }
    }

    private static readonly Dictionary<string, char> s_longFlags = new()
    {
        ["raw-output"] = 'r', ["compact-output"] = 'c', ["null-input"] = 'n', ["slurp"] = 's', ["sort-keys"] = 'S', ["join-output"] = 'j',
        ["raw-input"] = 'R', ["exit-status"] = 'e', ["ascii-output"] = 'a', ["monochrome-output"] = 'M', ["color-output"] = 'C', ["tab"] = 't',
    };

    private static Task<int> Run(CommandContext ctx)
    {
        // Set for the run and cleared after it, so a pool thread doesn't keep a finished shell (and its files) alive.
        (s_budget, s_ct, s_now, s_work) = (ctx.Budget, ctx.CancellationToken, ctx.Shell.Now, 0);
        try { return RunCore(ctx); }
        finally { (s_budget, s_ct) = (null, default); }
    }

    private static Task<int> RunCore(CommandContext ctx)
    {
        var args = ctx.Args;
        var flags = new HashSet<char>();
        var named = new Dictionary<string, object?>();
        var extra = new List<object?>();
        string? filter = null;
        var files = new List<string>();
        var indent = "  ";
        string? restMode = null; // With --args or --jsonargs, the remaining positionals are $ARGS.positional.
        for (int i = 0; i < args.Count;)
        {
            var arg = args[i++];
            if (arg is "--arg" or "--argjson" or "--slurpfile" or "--rawfile")
            {
                if (i + 1 >= args.Count)
                {
                    throw new ShellException($"{arg} takes two parameters (e.g. {arg} varname value)", 2);
                }

                string name = args[i], value = args[i + 1];
                i += 2;
                if (arg == "--arg")
                {
                    named[name] = value;
                }
                else if (arg == "--argjson")
                {
                    List<object?> values;
                    try { values = ParseStream(value); } catch (ShellException) { values = []; }
                    if (values.Count != 1)
                    {
                        throw new ShellException("Invalid JSON text passed to --argjson", 2);
                    }

                    named[name] = values[0];
                }
                else
                {
                    var text = ctx.Fs.ReadAllText(ctx.ResolvePath(value));
                    named[name] = arg == "--rawfile" ? text : ParseStream(text);
                }
                continue;
            }
            if (arg == "--indent")
            {
                if (i >= args.Count || !args[i].All(char.IsAsciiDigit) || args[i].Length == 0)
                {
                    throw new ShellException("--indent takes one parameter", 2);
                }

                indent = new string(' ', Math.Min(int.Parse(args[i++], s_inv), 7));
                continue;
            }
            if (arg is "--args" or "--jsonargs") { restMode = arg; continue; }
            if (arg.StartsWith("--") && arg.Length > 2)
            {
                if (!s_longFlags.TryGetValue(arg[2..], out var f))
                {
                    throw new ShellException($"Unknown option: {arg}", 2);
                }

                flags.Add(f);
                continue;
            }
            if (arg.StartsWith('-') && arg.Length > 1)
            {
                foreach (var c in arg[1..])
                {
                    if (!"rcnsSjReaMC".Contains(c))
                    {
                        throw new ShellException($"Unknown option: {arg}", 2);
                    }

                    flags.Add(c);
                }
                continue;
            }
            if (filter == null)
            {
                filter = arg;
            }
            else if (restMode == "--args")
            {
                extra.Add(arg);
            }
            else if (restMode == "--jsonargs")
            {
                var values = ParseStream(arg);
                if (values.Count != 1)
                {
                    throw new ShellException("Invalid JSON text passed to --jsonargs", 2);
                }

                extra.Add(values[0]);
            }
            else
            {
                files.Add(arg);
            }
        }
        if (filter == null)
        {
            throw new ShellException(CommandSpec.Message("jq", "missingFilter"), 2);
        }

        var node = CompileFilter(filter);
        int code = 0;

        List<object?> docs;
        if (flags.Contains('n'))
        {
            docs = [null];
        }
        else
        {
            var texts = Builtins.Inputs(ctx, files, () => code = 2).Select(t => t.Text).ToList();
            if (flags.Contains('R'))
            {
                var raw = string.Concat(texts);
                if (flags.Contains('s'))
                {
                    docs = [raw];
                }
                else
                {
                    var lines = raw.Length == 0 ? [] : raw.Split('\n').ToList();
                    if (raw.EndsWith('\n'))
                    {
                        lines.RemoveAt(lines.Count - 1);
                    }

                    docs = lines.Select(l => (object?)l).ToList();
                }
            }
            else
            {
                docs = texts.SelectMany(ParseStream).ToList();
                if (flags.Contains('s'))
                {
                    docs = [docs];
                }
            }
        }
        var variables = new Dictionary<string, object?>(named)
        {
            ["ARGS"] = new Dictionary<string, object?> { ["positional"] = extra, ["named"] = new Dictionary<string, object?>(named) },
            ["__loc__"] = new Dictionary<string, object?> { ["file"] = "<stdin>", ["line"] = 1.0 },
        };
        var unit = flags.Contains('c') ? "" : flags.Contains('t') ? "\t" : indent;
        var interp = new Interpreter(ctx.Shell.Environment, ctx.Budget, ctx.CancellationToken);
        object? last = null;
        bool any = false;
        var output = new List<(bool Err, string Text)>();
        foreach (var doc in docs)
        {
            try
            {
                foreach (var result in interp.Ev(node, doc, variables))
                {
                    last = result;
                    any = true;
                    var text = (flags.Contains('r') || flags.Contains('j')) && result is string s ? s : Dump(result, unit, flags.Contains('S'), flags.Contains('a'));
                    output.Add((false, flags.Contains('j') ? text : text + "\n"));
                }
            }
            catch (JqError e)
            {
                var msg = e.Value as string ?? Dump(e.Value) + " (not a string)";
                output.Add((true, $"jq: error (at <unknown>): {msg}\n"));
                code = 5;
            }
            catch (CompileError e) { throw new ShellException($"error: {e.Message}\njq: 1 compile error", 3); }
            catch (InsufficientExecutionStackException)
            {
                // The same end as every other check of the stack, whichever one the stack runs out at first.
                throw new LimitExceeded("maximum nesting level exceeded", "nesting");
            }
        }
        foreach (var (err, text) in output)
        {
            (err ? ctx.Stderr : ctx.Stdout).Write(text);
        }

        if (code == 0 && flags.Contains('e'))
        {
            return Task.FromResult(!any ? 4 : Truthy(last) ? 0 : 1);
        }

        return Task.FromResult(code);
    }
}

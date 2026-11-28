// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Topwater;

/// <summary>
/// Evaluates bash integer arithmetic, as used by <c>$(( ))</c>, <c>(( ))</c>, <c>let</c> and <c>for (( ; ; ))</c>.
/// </summary>
internal sealed class Arith
{
    private static readonly string[] s_ops =
    [
        "**=", "<<=", ">>=", "&&", "||", "==", "!=", "<=", ">=", "<<", ">>", "**", "++", "--", "+=", "-=", "*=", "/=", "%=",
        "&=", "|=", "^=", "+", "-", "*", "/", "%", "<", ">", "=", "!", "~", "&", "|", "^", "?", ":", "(", ")", ",",
    ];
    private static readonly HashSet<string> s_assignOps = ["=", "+=", "-=", "*=", "/=", "%=", "<<=", ">>=", "&=", "|=", "^=", "**="];
    private static readonly string[][] s_levels =
    [
        ["||"], ["&&"], ["|"], ["^"], ["&"], ["==", "!="], ["<", "<=", ">", ">="], ["<<", ">>"], ["+", "-"], ["*", "/", "%"],
    ];

    private readonly Shell _sh;
    private readonly string _src;
    private readonly List<string> _t;
    private int _p;

    private Arith(Shell sh, string src, List<string> tokens) { this._sh = sh; this._src = src; this._t = tokens; }

    public static long Eval(Shell sh, string expr, int depth = 0)
    {
        if (depth > 20)
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.RecursionExceeded, ("expression", expr)));
        }

        if (expr.Contains('$'))
        {
            expr = s_dollar.Replace(expr, m => sh.GetVariable(m.Groups[1].Value));
        }

        var starts = new List<int>();
        var tokens = Tokenize(expr, starts);
        if (tokens.Count == 0)
        {
            return 0;
        }

        var a = new Arith(sh, expr, tokens) { _depth = depth, _starts = starts };
        var v = a.Comma(true);
        if (a._p < tokens.Count)
        {
            throw a.Syntax(tokens[a._p]);
        }

        return v;
    }

    private int _depth;
    private List<int> _starts = [];

    private static readonly Regex s_dollar = new(@"\$\{?([A-Za-z_][A-Za-z0-9_]*|[0-9]+|[#?$])\}?");

    private static List<string> Tokenize(string s, List<int> starts)
    {
        var tokens = new List<string>();
        for (int i = 0; i < s.Length;)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            if (char.IsLetterOrDigit(s[i]) || s[i] == '_')
            {
                int j = i;
                while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_' || s[j] == '#'))
                {
                    j++;
                }
                // A name[subscript] is one operand, so an array element can be read, assigned and incremented anywhere.
                if (j < s.Length && s[j] == '[' && char.IsLetter(s[i]) || j < s.Length && s[j] == '[' && s[i] == '_')
                {
                    int depth = 0;
                    for (; j < s.Length; j++)
                    {
                        if (s[j] == '[')
                        {
                            depth++;
                        }
                        else if (s[j] == ']' && --depth == 0) { j++; break; }
                    }

                    if (depth > 0)
                    {
                        throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.ArithmeticBadSubscript, ("expression", s)));
                    }
                }
                starts.Add(i);
                tokens.Add(s[i..j]);
                i = j;
                continue;
            }
            var op = s_ops.FirstOrDefault(o => string.CompareOrdinal(s, i, o, 0, o.Length) == 0)
                     ?? throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.InvalidArithmeticOperator, ("expression", s), ("token", s[i..])));
            // `5--3` (as left after $a-$b is substituted) is two minus signs; `--` is a single operator only next to a name.
            bool nextIsName = i + 2 < s.Length && (char.IsLetter(s[i + 2]) || s[i + 2] == '_');
            if (op is "++" or "--" && !nextIsName && !(tokens.Count > 0 && IsIdent(tokens[^1])))
            {
                op = op[..1];
            }

            starts.Add(i);
            tokens.Add(op);
            i += op.Length;
        }
        return tokens;
    }

    private ShellException Syntax(string token) => new(CommandSpec.Format(CommandSpec.Diagnostics.ArithmeticSyntax, ("expression", this._src.Trim()), ("token", token)));
    private string? Peek => this._p < this._t.Count ? this._t[this._p] : null;
    private bool Accept(string s) { if (this.Peek != s) { return false; } this._p++; return true; }
    private static bool IsIdent(string s) => char.IsLetter(s[0]) || s[0] == '_';

    /// <summary>
    /// Reads a variable or a name[sub] element as a number. An empty or unset value is 0, and any other text is evaluated as an
    /// expression.
    /// </summary>
    private long Var(string name)
    {
        int open = name.IndexOf('[');
        var v = (open < 0 ? this._sh.GetVariable(name) : this._sh.GetElement(name[..open], name[(open + 1)..^1]) ?? "").Trim();
        if (v.Length == 0)
        {
            return 0;
        }
        // A value like 010 or 0x1f is a literal in its base, as if it had been written in the expression itself.
        return v.TrimStart('-', '+') is not ['0', _, ..] && long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : Eval(this._sh, v, this._depth + 1);
    }

    private void Set(string name, long v) => this._sh.SetVar(name, v.ToString(CultureInfo.InvariantCulture));

    private long Comma(bool ev)
    {
        var v = this.Assign(ev);
        while (this.Accept(","))
        {
            v = this.Assign(ev);
        }

        return v;
    }

    private long Assign(bool ev)
    {
        if (this._p + 1 < this._t.Count && IsIdent(this._t[this._p]) && s_assignOps.Contains(this._t[this._p + 1]))
        {
            var name = this._t[this._p];
            var op = this._t[this._p + 1];
            this._p += 2;
            int right = this._p;
            var r = this.Assign(ev);
            if (!ev)
            {
                return r;
            }

            var v = op == "=" ? r : this.Apply(op[..^1], this.Var(name), r, true, right);
            this.Set(name, v);
            return v;
        }
        return this.Ternary(ev);
    }

    private long Ternary(bool ev)
    {
        var c = this.Binary(0, ev);
        if (!this.Accept("?"))
        {
            return c;
        }

        var a = this.Assign(ev && c != 0);
        if (!this.Accept(":"))
        {
            throw this.Syntax(this.Peek ?? "end of expression");
        }

        var b = this.Assign(ev && c == 0);
        return c != 0 ? a : b;
    }

    private long Binary(int level, bool ev)
    {
        if (level == s_levels.Length)
        {
            return this.Power(ev);
        }

        var l = this.Binary(level + 1, ev);
        while (this.Peek is { } op && s_levels[level].Contains(op))
        {
            this._p++;
            if (op == "&&") { var r = this.Binary(level + 1, ev && l != 0); l = l != 0 && r != 0 ? 1 : 0; }
            else if (op == "||") { var r = this.Binary(level + 1, ev && l == 0); l = l != 0 || r != 0 ? 1 : 0; }
            else { int right = this._p; l = this.Apply(op, l, this.Binary(level + 1, ev), ev, right); }
        }
        return l;
    }

    /// <summary>
    /// Applies a binary operator to two operands.
    /// </summary>
    /// <param name="right">The index of the token where the right operand starts; bash's error message quotes the text from there on.</param>
    private long Apply(string op, long l, long r, bool ev, int right)
    {
        if (op is "/" or "%" && r == 0)
        {
            return ev ? throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.DivisionByZero, ("expression", this._src.TrimStart()),
                ("token", right < this._starts.Count ? this._src[this._starts[right]..] : ""))) : 0;
        }

        return op switch
        {
            "+" => l + r,
            "-" => l - r,
            "*" => l * r,
            "/" => r == -1 ? -l : l / r,
            "%" => r == -1 ? 0 : l % r,
            "**" => this.Pow(l, r),
            "<<" => l << (int)r,
            ">>" => l >> (int)r,
            "&" => l & r,
            "|" => l | r,
            "^" => l ^ r,
            "<" => l < r ? 1 : 0,
            "<=" => l <= r ? 1 : 0,
            ">" => l > r ? 1 : 0,
            ">=" => l >= r ? 1 : 0,
            "==" => l == r ? 1 : 0,
            "!=" => l != r ? 1 : 0,
            _ => throw this.Syntax(op),
        };
    }

    /// <summary>
    /// Raises a number to a power by squaring, wrapping around like bash's 64-bit arithmetic.
    /// </summary>
    private long Pow(long b, long e)
    {
        if (e < 0)
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.NegativeExponent, ("expression", this._src.Trim()), ("token", e.ToString())));
        }

        long r = 1;
        for (; e > 0; e >>= 1, b *= b)
        {
            if ((e & 1) != 0)
            {
                r *= b;
            }
        }

        return r;
    }

    /// <summary>
    /// Parses a literal in the given base; values past 64 bits wrap around as in bash.
    /// </summary>
    private static long ParseLiteral(string digits, int radix, string tok)
    {
        if (digits.Length == 0 || radix < 2 || radix > 64)
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.InvalidBase, ("token", tok)));
        }

        ulong v = 0;
        foreach (var c in digits)
        {
            int d = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'z' => c - 'a' + 10,
                >= 'A' and <= 'Z' => radix <= 36 ? c - 'A' + 10 : c - 'A' + 36,
                '@' => 62,
                '_' => 63,
                _ => 99,
            };
            if (d >= radix)
            {
                throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.ValueTooGreat, ("token", tok)));
            }

            v = unchecked(v * (ulong)radix + (ulong)d);
        }
        return unchecked((long)v);
    }

    private long Unary(bool ev)
    {
        // Every nesting level passes through here, and a stack overflow would kill the host process.
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new ShellException(CommandSpec.Diagnostics.ExpressionNested);
        }

        if (this.Accept("+"))
        {
            return this.Unary(ev);
        }

        if (this.Accept("-"))
        {
            return -this.Unary(ev);
        }

        if (this.Accept("!"))
        {
            return this.Unary(ev) == 0 ? 1 : 0;
        }

        if (this.Accept("~"))
        {
            return ~this.Unary(ev);
        }

        if (this.Peek is "++" or "--")
        {
            var op = this._t[this._p++];
            var name = this.Peek is { } n && IsIdent(n) ? n : throw this.Syntax(this.Peek ?? op);
            this._p++;
            if (!ev)
            {
                return 0;
            }

            var v = this.Var(name) + (op == "++" ? 1 : -1);
            this.Set(name, v);
            return v;
        }
        return this.Postfix(ev);
    }

    /// <summary>
    /// Parses <c>**</c>, which binds more loosely than unary minus in bash: <c>-2**2</c> is 4.
    /// </summary>
    private long Power(bool ev)
    {
        var b = this.Unary(ev);
        return this.Accept("**") ? this.Pow(b, this.Power(ev)) : b; // The operator is right-associative.
    }

    private long Postfix(bool ev)
    {
        if (this.Accept("("))
        {
            var v = this.Comma(ev);
            if (!this.Accept(")"))
            {
                throw this.Syntax(this.Peek ?? "end of expression");
            }

            return v;
        }
        var tok = this.Peek ?? throw this.Syntax("end of expression (operand expected)");
        this._p++;
        if (char.IsDigit(tok[0]))
        {
            try
            {
                if (tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    return ParseLiteral(tok.Length > 2 ? tok[2..] : "0", 16, tok);
                }

                if (tok.Contains('#')) { var parts = tok.Split('#', 2); return ParseLiteral(parts[1], int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var radix) ? radix : 0, tok); }
                if (tok.Length > 1 && tok[0] == '0')
                {
                    return ParseLiteral(tok, 8, tok);
                }

                return ParseLiteral(tok, 10, tok);
            }
            catch (Exception e) when (e is FormatException or ArgumentException or OverflowException)
            {
                throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.ValueTooGreat, ("token", tok)));
            }
        }
        if (!IsIdent(tok))
        {
            throw this.Syntax(tok);
        }

        if (this.Peek is "++" or "--")
        {
            var op = this._t[this._p++];
            var old = this.Var(tok);
            if (ev)
            {
                this.Set(tok, old + (op == "++" ? 1 : -1));
            }

            return old;
        }
        return this.Var(tok);
    }
}

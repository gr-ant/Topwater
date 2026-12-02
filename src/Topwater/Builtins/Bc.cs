// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;

namespace Topwater;

/// <summary>
/// Implements bc, the POSIX arbitrary-precision calculator language. It was written clean-room from the POSIX
/// specification, the bc(1) man page and the observed behaviour of GNU bc 1.07.1 on this machine.
/// </summary>
/// <remarks>
/// <para>
/// The design is deliberately independent of GNU bc's structure. A number is a <see cref="BigInteger"/> mantissa with
/// an integer scale (the count of fractional digits), so its value is Mantissa / 10^Scale. Programs are tokenized,
/// parsed into an AST, and the AST is evaluated directly. There is no digit-array arithmetic and no bytecode VM.
/// </para>
/// <para>
/// It matches GNU bc digit for digit on + - * / % ^ and sqrt, bc's scale rules, ibase and obase (including the
/// space-separated digit groups of obase &gt; 16, and ibase up to 16), truncation (never rounding), and the 70-column
/// line wrapping with a trailing backslash. The -l math library (s, c, a, l, e and j, default scale 20) is computed
/// here from Taylor series and argument-reduction identities; it is NOT ported from GNU's libmath.b. It is accurate
/// to the requested scale and may differ from GNU in the last digit or two.
/// </para>
/// <para>
/// bc input can run for minutes or build enormous numbers, so limits apply. One bc invocation is capped at 5 seconds
/// (a <see cref="System.Threading.CancellationTokenSource"/> linked to the context's cancellation token and checked
/// in the evaluation loop), and any single number is capped at 100,000 digits. Hitting either limit stops bc with an
/// error and a non-zero exit code.
/// </para>
/// <para>
/// shortcut: a parse error aborts the whole program, whereas GNU recovers statement by statement and runs the rest;
/// read() is unsupported and is a runtime error. Upgrade either one if agents need it.
/// </para>
/// </remarks>
internal static class Bc
{
    private const int MaxDigits = 100000;
    private static readonly TimeSpan s_timeLimit = TimeSpan.FromSeconds(5);

    public static void Register(Shell shell) => shell.Register("bc", Run);

    // ---- errors and limits -------------------------------------------------

    /// <summary>
    /// A bc runtime error, such as a division by zero or the square root of a negative number. It is reported, and then
    /// bc carries on.
    /// </summary>
    private sealed class BcError(string message) : Exception(message);
    /// <summary>
    /// A safety limit (the time or digit cap) was hit. The whole invocation stops with a non-zero exit code.
    /// </summary>
    private sealed class BcLimit(string message) : Exception(message);
    private sealed class BcParse(string message) : Exception(message);
    private sealed class Halt : Exception;
    private sealed class BreakEx : Exception;
    private sealed class ContinueEx : Exception;
    private sealed class ReturnEx(Num value) : Exception { public Num Value { get; } = value; }

    // ---- numbers: value = M / 10^S, S >= 0 ---------------------------------

    private readonly struct Num(BigInteger m, int s)
    {
        public readonly BigInteger M = m;
        public readonly int S = s;
        public bool IsZero => this.M.IsZero;
        public static readonly Num Zero = new(BigInteger.Zero, 0);
        public static readonly Num One = new(BigInteger.One, 0);
        public static Num Int(long v) => new(v, 0);
    }

    private static readonly BigInteger s_ten = 10;

    private static BigInteger Pow10(long n)
    {
        if (n < 0)
        {
            throw new BcError("internal: negative power of ten");
        }

        if (n > 4L * MaxDigits + 1000)
        {
            throw new BcLimit("bc: number too large");
        }

        return BigInteger.Pow(s_ten, (int)n);
    }

    private static int Digits(BigInteger m) => m.IsZero ? 1 : (int)Math.Floor(BigInteger.Log10(BigInteger.Abs(m))) + 1;

    private static Num Guard(Num x) // Enforces the per-number digit cap.
    {
        if (!x.M.IsZero && BigInteger.Log10(BigInteger.Abs(x.M)) >= MaxDigits)
        {
            throw new BcLimit("bc: number too large");
        }

        return x;
    }

    /// <summary>
    /// Re-expresses <paramref name="x"/> at a new scale, truncating extra fractional digits toward zero.
    /// </summary>
    private static Num Rescale(Num x, int newScale) =>
        newScale >= x.S ? new Num(x.M * Pow10(newScale - x.S), newScale)
                        : new Num(x.M / Pow10(x.S - newScale), newScale);

    private static Num Add(Num a, Num b)
    {
        int s = Math.Max(a.S, b.S);
        return Guard(new Num(a.M * Pow10(s - a.S) + b.M * Pow10(s - b.S), s));
    }

    private static Num Sub(Num a, Num b)
    {
        int s = Math.Max(a.S, b.S);
        return Guard(new Num(a.M * Pow10(s - a.S) - b.M * Pow10(s - b.S), s));
    }

    private static Num MulExact(Num a, Num b) => new(a.M * b.M, a.S + b.S);

    private static Num Mul(Num a, Num b, int scale)
    {
        int nat = a.S + b.S;
        int target = Math.Min(nat, Math.Max(scale, Math.Max(a.S, b.S)));
        return Guard(Rescale(new Num(a.M * b.M, nat), target));
    }

    private static Num Div(Num a, Num b, int scale)
    {
        if (b.IsZero)
        {
            throw new BcError("bc: divide by zero");
        }

        BigInteger num = a.M * Pow10((long)b.S + scale);
        BigInteger den = b.M * Pow10(a.S);
        return Guard(new Num(num / den, scale)); // BigInteger division truncates toward zero.
    }

    private static Num Mod(Num a, Num b, int scale)
    {
        if (b.IsZero)
        {
            throw new BcError("bc: modulo by zero");
        }

        return Guard(Sub(a, MulExact(Div(a, b, scale), b)));
    }

    private static Num Pow(Num a, Num expo, int scale)
    {
        BigInteger e = expo.M / Pow10(expo.S); // Truncate the exponent toward zero.
        if (e.IsZero)
        {
            return Num.One;
        }

        bool neg = e.Sign < 0;
        e = BigInteger.Abs(e);
        if (e > int.MaxValue)
        {
            throw new BcLimit("bc: number too large");
        }

        int ei = (int)e;
        if (!a.M.IsZero && (double)ei * BigInteger.Log10(BigInteger.Abs(a.M)) > MaxDigits + 1)
        {
            throw new BcLimit("bc: number too large");
        }

        var p = new Num(BigInteger.Pow(a.M, ei), a.S * ei); // This is a^|e|, computed exactly.
        if (neg)
        {
            return Div(Num.One, p, scale);
        }

        int target = Math.Min(p.S, Math.Max(scale, a.S));
        return Guard(Rescale(p, target));
    }

    private static int Compare(Num a, Num b)
    {
        int s = Math.Max(a.S, b.S);
        return (a.M * Pow10(s - a.S)).CompareTo(b.M * Pow10(s - b.S));
    }

    // The square root of the top half of the bits, recursively, then Newton's method from just above the root: one or two
    // full-size divisions, where starting from a power of two took one per bit of precision (minutes at scale=99999).
    private static BigInteger ISqrt(BigInteger n, CancellationToken token)
    {
        if (n.Sign <= 0)
        {
            return BigInteger.Zero;
        }

        long bits = n.GetBitLength();
        BigInteger x;
        if (bits <= 52)
        {
            x = (BigInteger)Math.Sqrt((double)n) + 1;
        }
        else
        {
            int k = (int)(bits / 4);
            x = (ISqrt(n >> (2 * k), token) + 1) << k; // Never below the root, so Newton's method comes down to it.
        }

        while (true)
        {
            token.ThrowIfCancellationRequested();
            BigInteger y = (x + (n / x)) >> 1;
            if (y >= x)
            {
                break;
            }

            x = y;
        }

        while (x * x > n)
        {
            x--;
        }

        return x;
    }

    private static Num Sqrt(Num a, int scale, CancellationToken token)
    {
        if (a.M.Sign < 0)
        {
            throw new BcError("bc: square root of a negative number");
        }

        if (a.M.IsZero)
        {
            return new Num(BigInteger.Zero, Math.Max(scale, a.S));
        }

        int rs = Math.Max(scale, a.S);
        if ((long)rs + Digits(a.M) / 2 + 1 > MaxDigits)
        {
            throw new BcLimit("bc: number too large");
        }

        return Guard(new Num(ISqrt(a.M * Pow10(2L * rs - a.S), token), rs));
    }

    private static Num Length(Num x)
    {
        BigInteger intPart = BigInteger.Abs(x.M) / Pow10(x.S);
        int len = (intPart.IsZero ? 0 : Digits(intPart)) + x.S;
        return Num.Int(len == 0 ? 1 : len);
    }

    // ---- number literal conversion (uses the current ibase at eval time) ---

    private static int DigitVal(char c) => c is >= '0' and <= '9' ? c - '0' : c is >= 'A' and <= 'Z' ? c - 'A' + 10 : 36;

    private static Num Convert(string raw, int ibase)
    {
        int dot = raw.IndexOf('.');
        string ip = dot < 0 ? raw : raw[..dot];
        string fp = dot < 0 ? "" : raw[(dot + 1)..];
        int totalDigits = ip.Length + fp.Length;
        BigInteger IntOf(string s)
        {
            BigInteger v = 0;
            foreach (char c in s)
            {
                int d = DigitVal(c);
                // A single-digit number keeps its full face value; in a multi-digit number, a digit >= ibase clamps
                // to ibase-1 (POSIX). shortcut: GNU is inconsistent for out-of-range letter digits in the fraction of
                // a tiny base (for example ibase=2; A.8), and that corner is not reproduced; normal digits in bases 2
                // to 16 match.
                if (totalDigits > 1 && d > ibase - 1)
                {
                    d = ibase - 1;
                }

                v = v * ibase + d;
            }
            return v;
        }
        BigInteger intVal = IntOf(ip);
        int k = fp.Length;
        BigInteger mant = intVal * Pow10(k);
        if (k > 0)
        {
            mant += IntOf(fp) * Pow10(k) / BigInteger.Pow(ibase, k); // Truncate the fraction to k decimals.
        }

        return new Num(mant, k);
    }

    // ---- output ------------------------------------------------------------

    private sealed class Out(TextWriter w)
    {
        private int _col;
        public void Str(string s)
        {
            foreach (char c in s)
            {
                this.Char(c);
            }
        }
        private void Char(char c)
        {
            if (c == '\n') { w.Write('\n'); this._col = 0; return; }
            if (this._col >= 68) { w.Write("\\\n"); this._col = 0; } // Wrap after 68 characters with a trailing backslash.
            w.Write(c);
            this._col++;
        }
    }

    private static string ToBase(BigInteger n, int obase) // Requires n >= 0 and obase in [2, 16].
    {
        if (n.IsZero)
        {
            return "0";
        }

        const string Ds = "0123456789ABCDEF";
        var sb = new StringBuilder();
        while (!n.IsZero) { sb.Insert(0, Ds[(int)(n % obase)]); n /= obase; }
        return sb.ToString();
    }

    private static string Format(Num x, int obase)
    {
        if (x.IsZero)
        {
            return "0";
        }

        var sb = new StringBuilder();
        if (x.M.Sign < 0)
        {
            sb.Append('-');
        }

        BigInteger mag = BigInteger.Abs(x.M);
        if (obase == 10)
        {
            // The digits as they are: the general loop below took a division per digit, 12 s for scale=99999.
            var digits = mag.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(x.S + 1, '0');
            var whole = digits[..^x.S].TrimStart('0');
            return sb.Append(whole).Append(x.S > 0 ? "." + digits[^x.S..] : "").ToString();
        }

        BigInteger scalePow = Pow10(x.S);
        BigInteger intPart = mag / scalePow, frac = mag % scalePow;

        if (obase <= 16)
        {
            if (!intPart.IsZero)
            {
                sb.Append(ToBase(intPart, obase));
            }
        }
        else if (!intPart.IsZero)
        {
            int width = (obase - 1).ToString().Length;
            foreach (var g in Groups(intPart, obase))
            {
                sb.Append(' ').Append(g.ToString().PadLeft(width, '0'));
            }
        }

        if (x.S > 0)
        {
            sb.Append('.');
            int n = 0; // The number of digits needed so that obase^n >= 10^scale.
            BigInteger p = BigInteger.One, limit = scalePow;
            while (p < limit) { p *= obase; n++; }
            BigInteger r = frac;
            int width = obase <= 16 ? 1 : (obase - 1).ToString().Length;
            for (int i = 0; i < n; i++)
            {
                r *= obase;
                BigInteger digit = r / scalePow;
                r %= scalePow;
                if (obase <= 16)
                {
                    sb.Append("0123456789ABCDEF"[(int)digit]);
                }
                else { if (i > 0) { sb.Append(' '); } sb.Append(digit.ToString().PadLeft(width, '0')); }
            }
        }
        return sb.ToString();
    }

    private static List<BigInteger> Groups(BigInteger n, int obase) // The most significant group comes first.
    {
        var list = new List<BigInteger>();
        if (n.IsZero) { list.Add(BigInteger.Zero); return list; }
        while (!n.IsZero) { list.Insert(0, n % obase); n /= obase; }
        return list;
    }

    // ---- AST ---------------------------------------------------------------

    private abstract record Node;
    private sealed record Lit(string Raw) : Node;
    private sealed record VarRef(string Name) : Node;
    private sealed record ArrRef(string Name, Node Index) : Node;
    private sealed record Reg(string Name) : Node;              // One of ibase, obase, scale or last.
    private sealed record Paren(Node Inner) : Node;             // Keeps (x=5) from being a top-level assignment.
    private sealed record UnOp(string Op, Node E) : Node;
    private sealed record BinOp(string Op, Node L, Node R) : Node;
    private sealed record Assign(Node Target, string Op, Node Rhs) : Node;
    private sealed record IncDec(Node Target, bool Pre, bool Inc) : Node;
    private sealed record Call(string Name, List<Node> Args) : Node;

    private abstract record Stmt;
    private sealed record ExprStmt(Node E) : Stmt;
    private sealed record StrStmt(string S) : Stmt;
    private sealed record PrintStmt(List<object> Items) : Stmt; // Each item is a Node or a string.
    private sealed record IfStmt(Node Cond, Stmt Then, Stmt? Else) : Stmt;
    private sealed record WhileStmt(Node Cond, Stmt Body) : Stmt;
    private sealed record ForStmt(Node? Init, Node? Cond, Node? Update, Stmt Body) : Stmt;
    private sealed record Block(List<Stmt> Body) : Stmt;
    private sealed record BreakStmt : Stmt;
    private sealed record ContinueStmt : Stmt;
    private sealed record ReturnStmt(Node? E) : Stmt;
    private sealed record HaltStmt : Stmt;
    private sealed record Empty : Stmt;
    private sealed record FuncDef(string Name, List<(string Name, bool Arr)> Params, List<(string Name, bool Arr)> Autos, List<Stmt> Body) : Stmt;

    // ---- tokenizer ---------------------------------------------------------

    private enum T { Num, Name, Str, Op, NL, Eof }
    private readonly record struct Tok(T Kind, string Text);

    private static readonly HashSet<string> s_keywords = ["if", "else", "while", "for", "break", "continue", "return",
        "print", "define", "auto", "halt", "quit", "length", "sqrt", "read", "last", "ibase", "obase", "scale"];

    private static List<Tok> Tokenize(string src)
    {
        var toks = new List<Tok>();
        int i = 0, n = src.Length;
        while (i < n)
        {
            char c = src[i];
            if (c == '\n') { toks.Add(new(T.NL, "\n")); i++; continue; }
            if (c is ' ' or '\t' or '\r') { i++; continue; }
            if (c == '\\' && i + 1 < n && src[i + 1] == '\n') { i += 2; continue; } // A line continuation.
            if (c == '#') { while (i < n && src[i] != '\n') { i++; } continue; }         // A # comment.
            if (c == '/' && i + 1 < n && src[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(src[i] == '*' && src[i + 1] == '/'))
                {
                    i++;
                }

                i += 2;
                continue;
            }
            if (c == '"')
            {
                int j = ++i;
                while (i < n && src[i] != '"')
                {
                    i++;
                }

                toks.Add(new(T.Str, src[j..i]));
                if (i < n)
                {
                    i++;
                }

                continue;
            }
            if (char.IsDigit(c) || (c >= 'A' && c <= 'Z') || (c == '.' && i + 1 < n && char.IsDigit(src[i + 1])))
            {
                int j = i;
                while (i < n && (char.IsDigit(src[i]) || (src[i] >= 'A' && src[i] <= 'Z')))
                {
                    i++;
                }

                if (i < n && src[i] == '.')
                {
                    i++; while (i < n && (char.IsDigit(src[i]) || (src[i] >= 'A' && src[i] <= 'Z')))
                    {
                        i++;
                    }
                }
                toks.Add(new(T.Num, src[j..i]));
                continue;
            }
            if (c >= 'a' && c <= 'z')
            {
                int j = i;
                while (i < n && (src[i] is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
                {
                    i++;
                }

                toks.Add(new(T.Name, src[j..i]));
                continue;
            }
            // Operators, matched greedily on the two-character forms.
            string two = i + 1 < n ? src.Substring(i, 2) : "";
            if (two is "==" or "!=" or "<=" or ">=" or "&&" or "||" or "++" or "--"
                or "+=" or "-=" or "*=" or "/=" or "%=" or "^=") { toks.Add(new(T.Op, two)); i += 2; continue; }
            if ("+-*/%^=<>!()[]{},;.".IndexOf(c) >= 0) { toks.Add(new(T.Op, c.ToString())); i++; continue; }
            throw new BcParse($"bc: illegal character: {c}");
        }
        toks.Add(new(T.Eof, ""));
        return toks;
    }

    // ---- parser ------------------------------------------------------------

    private sealed class Parser(List<Tok> toks)
    {
        // Counted, so deep nesting ends the same way on a small or a big stack; Enter also checks the stack.
        private readonly CallBudget.Nesting _nest = CallBudget.Depth(10_000, static () => new LimitExceeded("maximum nesting level exceeded", "nesting"));

        private int _p;
        private Tok Cur => toks[this._p];
        private Tok Next => toks[Math.Min(this._p + 1, toks.Count - 1)];
        private bool IsOp(string s) => this.Cur.Kind == T.Op && this.Cur.Text == s;
        private bool IsKw(string s) => this.Cur.Kind == T.Name && this.Cur.Text == s;
        private Tok Eat() => toks[this._p++];
        private void Expect(string op) { if (!this.IsOp(op)) { throw new BcParse($"bc: syntax error, expected '{op}'"); } this._p++; }
        private void SkipNL()
        {
            while (this.Cur.Kind == T.NL)
            {
                this._p++;
            }
        }
        private void SkipSep()
        {
            while (this.Cur.Kind == T.NL || this.IsOp(";"))
            {
                this._p++;
            }
        }

        public List<Stmt> Program()
        {
            var list = new List<Stmt>();
            this.SkipSep();
            while (this.Cur.Kind != T.Eof)
            {
                list.Add(this.Statement());
                if (this.Cur.Kind is T.NL || this.IsOp(";"))
                {
                    this.SkipSep();
                }
                else if (this.Cur.Kind != T.Eof && !this.IsOp("}"))
                {
                    this.SkipSep();
                }
            }
            return list;
        }

        private Stmt Statement()
        {
            using var level = this._nest.Enter();
            if (this.Cur.Kind == T.Str)
            {
                return new StrStmt(this.Eat().Text);
            }

            if (this.IsOp("{"))
            {
                this._p++;
                var body = new List<Stmt>();
                this.SkipSep();
                while (!this.IsOp("}") && this.Cur.Kind != T.Eof) { body.Add(this.Statement()); this.SkipSep(); }
                this.Expect("}");
                return new Block(body);
            }
            if (this.IsOp(";")) { return new Empty(); }
            if (this.Cur.Kind == T.Name)
            {
                switch (this.Cur.Text)
                {
                    case "if": return this.IfStatement();
                    case "while": return this.WhileStatement();
                    case "for": return this.ForStatement();
                    case "define": return this.DefineStatement();
                    case "print": return this.PrintStatement();
                    case "break": this._p++; return new BreakStmt();
                    case "continue": this._p++; return new ContinueStmt();
                    case "halt" or "quit": this._p++; return new HaltStmt();
                    case "return": return this.ReturnStatement();
                }
            }

            return new ExprStmt(this.Expr());
        }

        private Stmt SingleStatement() { this.SkipNL(); return this.Statement(); }

        private Stmt IfStatement()
        {
            this._p++; this.Expect("("); var cond = this.Expr(); this.Expect(")");
            var then = this.SingleStatement();
            Stmt? els = null;
            int save = this._p; this.SkipNL();
            if (this.IsKw("else")) { this._p++; els = this.SingleStatement(); }
            else
            {
                this._p = save;
            }

            return new IfStmt(cond, then, els);
        }

        private Stmt WhileStatement()
        {
            this._p++; this.Expect("("); var cond = this.Expr(); this.Expect(")");
            return new WhileStmt(cond, this.SingleStatement());
        }

        private Stmt ForStatement()
        {
            this._p++; this.Expect("(");
            Node? init = this.IsOp(";") ? null : this.Expr(); this.Expect(";");
            Node? cond = this.IsOp(";") ? null : this.Expr(); this.Expect(";");
            Node? upd = this.IsOp(")") ? null : this.Expr(); this.Expect(")");
            return new ForStmt(init, cond, upd, this.SingleStatement());
        }

        private Stmt ReturnStatement()
        {
            this._p++;
            if (this.Cur.Kind is T.NL or T.Eof || this.IsOp(";") || this.IsOp("}"))
            {
                return new ReturnStmt(null);
            }

            return new ReturnStmt(this.Expr());
        }

        private Stmt PrintStatement()
        {
            this._p++;
            var items = new List<object>();
            do
            {
                if (this.Cur.Kind == T.Str)
                {
                    items.Add(this.Eat().Text);
                }
                else
                {
                    items.Add(this.Expr());
                }
            } while (this.IsOp(",") && this.Eat().Text == ",");
            return new PrintStmt(items);
        }

        private Stmt DefineStatement()
        {
            this._p++;
            string name = this.Cur.Kind == T.Name ? this.Eat().Text : throw new BcParse("bc: syntax error in define");
            this.Expect("(");
            var ps = new List<(string, bool)>();
            while (!this.IsOp(")"))
            {
                string pn = this.Eat().Text;
                bool arr = false;
                if (this.IsOp("[")) { this._p++; this.Expect("]"); arr = true; }
                ps.Add((pn, arr));
                if (this.IsOp(","))
                {
                    this._p++;
                }
            }
            this.Expect(")"); this.SkipNL(); this.Expect("{"); this.SkipSep();
            var autos = new List<(string, bool)>();
            while (this.IsKw("auto"))
            {
                this._p++;
                while (true)
                {
                    string an = this.Eat().Text;
                    bool arr = false;
                    if (this.IsOp("[")) { this._p++; this.Expect("]"); arr = true; }
                    autos.Add((an, arr));
                    if (this.IsOp(",")) { this._p++; continue; }
                    break;
                }
                this.SkipSep();
            }
            var body = new List<Stmt>();
            while (!this.IsOp("}") && this.Cur.Kind != T.Eof) { body.Add(this.Statement()); this.SkipSep(); }
            this.Expect("}");
            return new FuncDef(name, ps, autos, body);
        }

        // The expression grammar, from low to high precedence:
        //   assign  ->  '=' and the op= forms, right-associative, with an lvalue on the left
        //   ||  ->  &&  ->  !  ->  relational  ->  + -  ->  * / %  ->  unary -  ->  ^  ->  ++/-- / primary
        private Node Expr()
        {
            using var level = this._nest.Enter();
            var node = this.Or();
            if (this.Cur.Kind == T.Op && this.Cur.Text is "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "^=")
            {
                if (node is not (VarRef or ArrRef or Reg))
                {
                    throw new BcParse("bc: syntax error, invalid assignment");
                }

                string op = this.Eat().Text;
                return new Assign(node, op, this.Expr());
            }
            return node;
        }

        private Node Or() { var l = this.And(); while (this.IsOp("||")) { this._p++; l = new BinOp("||", l, this.And()); } return l; }
        private Node And() { var l = this.Not(); while (this.IsOp("&&")) { this._p++; l = new BinOp("&&", l, this.Not()); } return l; }
        private Node Not() { using var level = this._nest.Enter(); if (this.IsOp("!")) { this._p++; return new UnOp("!", this.Not()); } return this.Rel(); }

        private Node Rel()
        {
            var l = this.AddSub();
            while (this.Cur.Kind == T.Op && this.Cur.Text is "==" or "!=" or "<=" or ">=" or "<" or ">")
            { string op = this.Eat().Text; l = new BinOp(op, l, this.AddSub()); }
            return l;
        }

        private Node AddSub()
        {
            var l = this.MulDiv();
            while (this.IsOp("+") || this.IsOp("-")) { string op = this.Eat().Text; l = new BinOp(op, l, this.MulDiv()); }
            return l;
        }

        private Node MulDiv()
        {
            var l = this.Power();
            while (this.IsOp("*") || this.IsOp("/") || this.IsOp("%")) { string op = this.Eat().Text; l = new BinOp(op, l, this.Power()); }
            return l;
        }

        private Node Power() // Right-associative. The base and the exponent are unary expressions, so -2^2 == (-2)^2 and 2^-2 works.
        {
            var b = this.Unary();
            if (this.IsOp("^")) { this._p++; return new BinOp("^", b, this.Power()); }
            return b;
        }

        private Node Unary()
        {
            using var level = this._nest.Enter();
            if (this.IsOp("-")) { this._p++; return new UnOp("-", this.Unary()); }
            if (this.IsOp("++") || this.IsOp("--")) { bool inc = this.Eat().Text == "++"; var t = this.Unary(); return new IncDec(t, true, inc); }
            return this.Postfix();
        }

        private Node Postfix()
        {
            var e = this.Primary();
            if ((this.IsOp("++") || this.IsOp("--")) && e is VarRef or ArrRef or Reg)
            { bool inc = this.Eat().Text == "++"; return new IncDec(e, false, inc); }
            return e;
        }

        private Node Primary()
        {
            if (this.IsOp("(")) { this._p++; var e = this.Expr(); this.Expect(")"); return new Paren(e); }
            if (this.Cur.Kind == T.Num)
            {
                return new Lit(this.Eat().Text);
            }

            if (this.IsOp(".")) { this._p++; return new Reg("last"); }
            if (this.Cur.Kind == T.Name)
            {
                string name = this.Eat().Text;
                if (this.IsOp("("))
                {
                    this._p++;
                    var args = new List<Node>();
                    while (!this.IsOp(")"))
                    {
                        // An array passed to a function, written name[].
                        if (this.Cur.Kind == T.Name && this.Next.Kind == T.Op && this.Next.Text == "[" && toks[Math.Min(this._p + 2, toks.Count - 1)].Text == "]")
                        { args.Add(new ArrRef(this.Eat().Text, null!)); this._p += 2; }
                        else
                        {
                            args.Add(this.Expr());
                        }

                        if (this.IsOp(","))
                        {
                            this._p++;
                        }
                    }
                    this.Expect(")");
                    return new Call(name, args);
                }
                if (this.IsOp("[")) { this._p++; var idx = this.Expr(); this.Expect("]"); return new ArrRef(name, idx); }
                if (name is "ibase" or "obase" or "scale" or "last")
                {
                    return new Reg(name);
                }

                return new VarRef(name);
            }
            throw new BcParse($"bc: syntax error near '{this.Cur.Text}'");
        }
    }

    // ---- evaluator ---------------------------------------------------------

    private sealed class Eval
    {
        private readonly Out _out;
        private readonly bool _mathlib;
        private readonly CancellationToken _token;
        private int _ibase = 10, _obase = 10, _scale, _depth, _ticks;
        private Num _last = Num.Zero;
        private readonly Dictionary<string, Num> _vars = new();
        private readonly Dictionary<string, Dictionary<BigInteger, Num>> _arrays = new();
        private readonly Dictionary<string, FuncDef> _funcs = new();
        public TextWriter Err = TextWriter.Null;

        public Eval(Out o, bool mathlib, CancellationToken token)
        {
            this._out = o; this._mathlib = mathlib; this._token = token; if (mathlib)
            {
                this._scale = 20;
            }
        }

        private void Tick()
        {
            if ((++this._ticks & 0x3ff) == 0)
            {
                this._token.ThrowIfCancellationRequested();
            }
        }

        public void Run(List<Stmt> prog)
        {
            // Define the functions first, so forward calls resolve.
            foreach (var s in prog)
            {
                if (s is FuncDef f)
                {
                    this._funcs[f.Name] = f;
                }
            }

            foreach (var s in prog)
            {
                if (s is FuncDef)
                {
                    continue;
                }

                try { this.Exec(s); }
                catch (BcError e) { this.Err.WriteLine(e.Message); }
            }
        }

        private void Exec(Stmt s)
        {
            Shell.CheckStack();
            this.Tick();
            switch (s)
            {
                case FuncDef f: this._funcs[f.Name] = f; break;
                case Empty: break;
                case HaltStmt: throw new Halt();
                case BreakStmt: throw new BreakEx();
                case ContinueStmt: throw new ContinueEx();
                case ReturnStmt r: throw new ReturnEx(r.E == null ? Num.Zero : this.EvalN(r.E));
                case Block b: foreach (var x in b.Body) { this.Exec(x); } break;
                case StrStmt str: this._out.Str(Unescape(str.S)); break;
                case ExprStmt es:
                    var v = this.EvalN(es.E);
                    if (es.E is not Assign) { this._out.Str(Format(v, this._obase)); this._out.Str("\n"); this._last = v; }
                    break;
                case PrintStmt p:
                    foreach (var item in p.Items)
                    {
                        if (item is string lit)
                        {
                            this._out.Str(Unescape(lit));
                        }
                        else { var pv = this.EvalN((Node)item); this._out.Str(Format(pv, this._obase)); this._last = pv; }
                    }

                    break;
                case IfStmt i:
                    if (!this.EvalN(i.Cond).IsZero)
                    {
                        this.Exec(i.Then);
                    }
                    else if (i.Else != null)
                    {
                        this.Exec(i.Else);
                    }
                    break;
                case WhileStmt w:
                    while (!this.EvalN(w.Cond).IsZero) { this.Tick(); try { this.Exec(w.Body); } catch (BreakEx) { break; } catch (ContinueEx) { } }
                    break;
                case ForStmt fr:
                    if (fr.Init != null)
                    {
                        this.EvalN(fr.Init);
                    }

                    while (fr.Cond == null || !this.EvalN(fr.Cond).IsZero)
                    {
                        this.Tick();
                        try { this.Exec(fr.Body); } catch (BreakEx) { break; } catch (ContinueEx) { }
                        if (fr.Update != null)
                        {
                            this.EvalN(fr.Update);
                        }
                    }
                    break;
            }
        }

        private Num EvalN(Node n)
        {
            Shell.CheckStack();
            switch (n)
            {
                case Lit l: return Convert(l.Raw, this._ibase);
                case Paren p: return this.EvalN(p.Inner);
                case VarRef v: return this._vars.GetValueOrDefault(v.Name, Num.Zero);
                case Reg r: return r.Name switch { "ibase" => Num.Int(this._ibase), "obase" => Num.Int(this._obase), "scale" => Num.Int(this._scale), _ => this._last };
                case ArrRef a: return this.Arr(a.Name).GetValueOrDefault(this.Index(a.Index), Num.Zero);
                case UnOp u when u.Op == "-": var e = this.EvalN(u.E); return new Num(-e.M, e.S);
                case UnOp u: return this.EvalN(u.E).IsZero ? Num.One : Num.Zero; // The "!" operator.
                case BinOp b: return this.Bin(b);
                case Assign asn: return this.DoAssign(asn);
                case IncDec id: return this.DoIncDec(id);
                case Call c: return this.DoCall(c);
            }
            throw new BcError("bc: internal: bad node");
        }

        private Num Bin(BinOp b)
        {
            if (b.Op == "&&")
            {
                return !this.EvalN(b.L).IsZero && !this.EvalN(b.R).IsZero ? Num.One : Num.Zero;
            }

            if (b.Op == "||")
            {
                return !this.EvalN(b.L).IsZero || !this.EvalN(b.R).IsZero ? Num.One : Num.Zero;
            }

            var l = this.EvalN(b.L);
            var r = this.EvalN(b.R);
            switch (b.Op)
            {
                case "+": return Add(l, r);
                case "-": return Sub(l, r);
                case "*": return Mul(l, r, this._scale);
                case "/": return Div(l, r, this._scale);
                case "%": return Mod(l, r, this._scale);
                case "^": return Pow(l, r, this._scale);
            }
            int cmp = Compare(l, r);
            bool res = b.Op switch { "==" => cmp == 0, "!=" => cmp != 0, "<" => cmp < 0, "<=" => cmp <= 0, ">" => cmp > 0, _ => cmp >= 0 };
            return res ? Num.One : Num.Zero;
        }

        private Num Apply(string op, Num l, Num r) => op switch
        {
            "+=" => Add(l, r),
            "-=" => Sub(l, r),
            "*=" => Mul(l, r, this._scale),
            "/=" => Div(l, r, this._scale),
            "%=" => Mod(l, r, this._scale),
            "^=" => Pow(l, r, this._scale),
            _ => r,
        };

        private Num DoAssign(Assign a)
        {
            Num cur = a.Op == "=" ? Num.Zero : this.EvalN(a.Target); // An op= assignment reads the target before the right-hand side.
            Num val = this.Apply(a.Op, cur, this.EvalN(a.Rhs));
            return this.Store(a.Target, val);
        }

        private Num DoIncDec(IncDec id)
        {
            Num cur = this.EvalN(id.Target);
            Num next = id.Inc ? Add(cur, Num.One) : Sub(cur, Num.One);
            this.Store(id.Target, next);
            return id.Pre ? next : cur;
        }

        private Num Store(Node target, Num val)
        {
            switch (target)
            {
                case VarRef v: this._vars[v.Name] = val; return val;
                case ArrRef a: this.Arr(a.Name)[this.Index(a.Index)] = val; return val;
                case Reg r:
                    long iv = (long)(val.M / Pow10(val.S)); // Registers take the integer part.
                    switch (r.Name)
                    {
                        case "ibase": if (iv < 2) { this.Err.WriteLine("bc: ibase too small, set to 2"); iv = 2; } this._ibase = (int)Math.Min(iv, 16); return Num.Int(this._ibase);
                        case "obase": if (iv < 2) { this.Err.WriteLine("bc: obase too small, set to 2"); iv = 2; } this._obase = (int)iv; return Num.Int(this._obase);
                        case "scale": if (iv < 0) { this.Err.WriteLine("bc: negative scale, set to 0"); iv = 0; } this._scale = (int)iv; return Num.Int(this._scale);
                        default: this._last = val; return val;
                    }
            }
            throw new BcError("bc: cannot assign");
        }

        private Dictionary<BigInteger, Num> Arr(string name) => this._arrays.TryGetValue(name, out var a) ? a : this._arrays[name] = new();
        private BigInteger Index(Node idx) { var v = this.EvalN(idx); return v.M / Pow10(v.S); }

        private Num DoCall(Call c)
        {
            switch (c.Name)
            {
                case "sqrt": return Sqrt(this.EvalN(c.Args[0]), this._scale, this._token);
                case "length": return Length(this.EvalN(c.Args[0]));
                case "scale": return Num.Int(this.EvalN(c.Args[0]).S);
                case "read": throw new BcError("bc: read() is not supported");
            }
            if (this._mathlib && c.Name is "s" or "c" or "a" or "l" or "e" or "j")
            {
                return this.MathFn(c.Name, c.Args);
            }

            if (this._funcs.TryGetValue(c.Name, out var fn))
            {
                return this.CallUser(fn, c.Args);
            }

            throw new BcError($"bc: function {c.Name} not defined");
        }

        private Num CallUser(FuncDef fn, List<Node> args)
        {
            if (++this._depth > 2000) { this._depth--; throw new BcError("bc: recursion too deep"); }
            // Evaluate the arguments in the caller's scope first.
            var argVals = new List<Num>();
            var argArrays = new List<Dictionary<BigInteger, Num>?>();
            for (int k = 0; k < fn.Params.Count; k++)
            {
                if (fn.Params[k].Arr)
                {
                    argArrays.Add(args[k] is ArrRef ar ? new Dictionary<BigInteger, Num>(this.Arr(ar.Name)) : new());
                    argVals.Add(Num.Zero);
                }
                else { argVals.Add(this.EvalN(args[k])); argArrays.Add(null); }
            }
            // Save, bind, run and restore: bc's dynamic scoping for parameters and autos.
            var savedV = new List<(string, bool, Num)>();
            var savedA = new List<(string, bool, Dictionary<BigInteger, Num>?)>();
            void SaveV(string nm) { savedV.Add((nm, this._vars.TryGetValue(nm, out var old), old)); }
            void SaveA(string nm) { savedA.Add((nm, this._arrays.TryGetValue(nm, out var old), old)); }
            try
            {
                for (int k = 0; k < fn.Params.Count; k++)
                {
                    var (pn, arr) = fn.Params[k];
                    if (arr) { SaveA(pn); this._arrays[pn] = argArrays[k]!; }
                    else { SaveV(pn); this._vars[pn] = argVals[k]; }
                }
                foreach (var (an, arr) in fn.Autos)
                {
                    if (arr) { SaveA(an); this._arrays[an] = new(); } else { SaveV(an); this._vars[an] = Num.Zero; }
                }

                try
                {
                    foreach (var st in fn.Body)
                    {
                        this.Exec(st);
                    }
                }
                catch (ReturnEx rex) { return rex.Value; }
                return Num.Zero;
            }
            finally
            {
                for (int k = savedV.Count - 1; k >= 0; k--)
                {
                    var (nm, had, old) = savedV[k]; if (had)
                    {
                        this._vars[nm] = old;
                    }
                    else
                    {
                        this._vars.Remove(nm);
                    }
                }
                for (int k = savedA.Count - 1; k >= 0; k--)
                {
                    var (nm, had, old) = savedA[k]; if (had)
                    {
                        this._arrays[nm] = old!;
                    }
                    else
                    {
                        this._arrays.Remove(nm);
                    }
                }
                this._depth--;
            }
        }

        // ---- math library (-l): computed from series/identities, truncated to the requested scale ----
        // These are not GNU's libmath.b. They match GNU digit for digit at scale 5 and above (verified by
        // differential runs). At very low scales (1-4) they can differ in the last digit; there, this value is the
        // correct truncation, and GNU's own guard-digit scheme makes its result slightly less accurate.

        private int Ws => this._scale + 20; // The internal working scale: 20 guard digits.

        private Num MathFn(string name, List<Node> args)
        {
            int outScale = this._scale;
            Num r = name switch
            {
                "s" => this.Sin(this.EvalN(args[0])),
                "c" => this.Cos(this.EvalN(args[0])),
                "a" => this.Atan(this.EvalN(args[0])),
                "l" => this.Ln(this.EvalN(args[0])),
                "e" => this.Exp(this.EvalN(args[0])),
                _ => this.Bessel(this.EvalN(args[0]), this.EvalN(args[1])),
            };
            return Rescale(r, outScale);
        }

        private Num MulI(Num a, Num b) => Mul(a, b, this.Ws);
        private Num DivI(Num a, Num b) => Div(a, b, this.Ws);

        private Num Pi() => this.MulI(Num.Int(4), this.Atan(Num.One)); // Pi at the working scale.

        private Num Exp(Num x)
        {
            // Range reduction: e^x = (e^(x/2^k))^(2^k) with |x/2^k| < 1, then a Taylor series.
            int k = 0;
            Num t = x;
            while (Compare(new Num(BigInteger.Abs(t.M), t.S), Num.One) > 0) { t = this.DivI(t, Num.Int(2)); k++; }
            Num term = Num.One, sum = Num.One;
            for (int i = 1; i < 100000; i++)
            {
                this.Tick();
                term = this.DivI(this.MulI(term, t), Num.Int(i));
                if (term.IsZero)
                {
                    break;
                }

                sum = Add(sum, term);
            }
            for (int i = 0; i < k; i++)
            {
                sum = this.MulI(sum, sum);
            }

            return sum;
        }

        private Num Ln(Num x)
        {
            if (x.M.Sign <= 0)
            {
                throw new BcError("bc: cannot take the logarithm of a non-positive number");
            }
            // ln(x) = m*ln(2) + 2*(y + y^3/3 + y^5/5 + ...), where y = (a-1)/(a+1) and a = x/2^m is in [2/3, 4/3].
            int m = 0;
            Num a = x, three = Num.Int(3), two = Num.Int(2);
            while (Compare(this.MulI(a, two), three) > 0) { a = this.DivI(a, two); m++; }      // While a > 3/2.
            while (Compare(this.MulI(a, three), two) < 0) { a = this.MulI(a, two); m--; }       // While a < 2/3.
            Num y = this.DivI(Sub(a, Num.One), Add(a, Num.One));
            Num y2 = this.MulI(y, y), term = y, sum = y;
            for (int i = 3; i < 200000; i += 2)
            {
                this.Tick();
                term = this.MulI(term, y2);
                Num add = this.DivI(term, Num.Int(i));
                if (add.IsZero)
                {
                    break;
                }

                sum = Add(sum, add);
            }
            Num ln = this.MulI(two, sum);
            if (m != 0)
            {
                ln = Add(ln, this.MulI(Num.Int(m), this.Ln2()));
            }

            return ln;
        }

        private Num _ln2;
        private Num Ln2()
        {
            if (!this._ln2.IsZero)
            {
                return this._ln2;
            }
            // ln 2 = 2*(y + y^3/3 + ...), where y = 1/3.
            Num y = this.DivI(Num.One, Num.Int(3)), y2 = this.MulI(y, y), term = y, sum = y;
            for (int i = 3; i < 200000; i += 2)
            {
                this.Tick();
                term = this.MulI(term, y2);
                Num add = this.DivI(term, Num.Int(i));
                if (add.IsZero)
                {
                    break;
                }

                sum = Add(sum, add);
            }
            return this._ln2 = this.MulI(Num.Int(2), sum);
        }

        private Num Sin(Num x)
        {
            // Reduce modulo 2*pi into [-pi, pi], then into [-pi/2, pi/2] using sin(pi - r) = sin(r).
            Num pi = this.Pi(), twoPi = this.MulI(Num.Int(2), pi), halfPi = this.DivI(pi, Num.Int(2));
            Num q = Div(x, twoPi, 0);                 // The approximate whole number of turns (truncated).
            Num r = Sub(x, this.MulI(q, twoPi));
            while (Compare(r, pi) > 0)
            {
                r = Sub(r, twoPi);
            }

            while (Compare(r, new Num(-pi.M, pi.S)) < 0)
            {
                r = Add(r, twoPi);
            }

            int sign = 1;
            if (Compare(r, halfPi) > 0)
            {
                r = Sub(pi, r);
            }
            else if (Compare(r, new Num(-halfPi.M, halfPi.S)) < 0) { r = Sub(new Num(-pi.M, pi.S), r); }
            Num term = r, sum = r, r2 = this.MulI(r, r);
            for (int i = 3; i < 200000; i += 2)
            {
                this.Tick();
                term = this.DivI(this.MulI(term, r2), Num.Int((long)i * (i - 1)));
                term = new Num(-term.M, term.S);
                if (term.IsZero)
                {
                    break;
                }

                sum = Add(sum, term);
            }
            return new Num(sign * sum.M, sum.S);
        }

        private Num Cos(Num x)
        {
            // Reduce modulo 2*pi into [-pi, pi], then into [-pi/2, pi/2] using cos(pi - r) = -cos(r).
            Num pi = this.Pi(), twoPi = this.MulI(Num.Int(2), pi), halfPi = this.DivI(pi, Num.Int(2));
            Num q = Div(x, twoPi, 0);
            Num r = Sub(x, this.MulI(q, twoPi));
            while (Compare(r, pi) > 0)
            {
                r = Sub(r, twoPi);
            }

            while (Compare(r, new Num(-pi.M, pi.S)) < 0)
            {
                r = Add(r, twoPi);
            }

            int sign = 1;
            if (Compare(r, halfPi) > 0) { r = Sub(pi, r); sign = -1; }
            else if (Compare(r, new Num(-halfPi.M, halfPi.S)) < 0) { r = Add(pi, r); sign = -1; }
            Num term = Num.One, sum = Num.One, r2 = this.MulI(r, r);
            for (int i = 2; i < 200000; i += 2)
            {
                this.Tick();
                term = this.DivI(this.MulI(term, r2), Num.Int((long)i * (i - 1)));
                term = new Num(-term.M, term.S);
                if (term.IsZero)
                {
                    break;
                }

                sum = Add(sum, term);
            }
            return new Num(sign * sum.M, sum.S);
        }

        private Num Atan(Num x)
        {
            // Halving: atan(x) = 2*atan(x/(1+sqrt(1+x^2))), applied until |x| is small, then a Taylor series.
            int k = 0;
            Num t = x, tenth = new Num(1, 1); // The value 0.1.
            while (Compare(new Num(BigInteger.Abs(t.M), t.S), tenth) > 0)
            {
                Num s = Sqrt(Add(Num.One, this.MulI(t, t)), this.Ws, this._token);
                t = this.DivI(t, Add(Num.One, s));
                k++;
            }
            Num term = t, sum = t, t2 = this.MulI(t, t);
            for (int i = 3; i < 200000; i += 2)
            {
                this.Tick();
                term = this.MulI(term, t2);
                term = new Num(-term.M, term.S);
                Num add = this.DivI(term, Num.Int(i));
                if (add.IsZero)
                {
                    break;
                }

                sum = Add(sum, add);
            }
            return this.MulI(Num.Int(BigInteger.Pow(2, k) > int.MaxValue ? throw new BcError("bc: atan overflow") : (long)BigInteger.Pow(2, k)), sum);
        }

        private Num Bessel(Num order, Num x)
        {
            long n = (long)(order.M / Pow10(order.S));
            int sign = 1;
            if (n < 0)
            {
                n = -n; if ((n & 1) == 1)
                {
                    sign = -1;
                }
            }
            // J_n(x) = sum_{m>=0} (-1)^m / (m! (m+n)!) * (x/2)^(2m+n).
            Num half = this.DivI(x, Num.Int(2));
            Num half2 = this.MulI(half, half);
            Num powTerm = Num.One; // The value (x/2)^n.
            for (long i = 0; i < n; i++)
            {
                powTerm = this.MulI(powTerm, half);
            }

            BigInteger fact = 1;
            for (long i = 2; i <= n; i++)
            {
                fact *= i; // The value n!.
            }

            Num term = this.DivI(powTerm, new Num(fact, 0)); // The m=0 term.
            Num sum = term;
            for (int m = 1; m < 200000; m++)
            {
                this.Tick();
                // term_m = term_{m-1} * (-(x/2)^2) / (m * (m+n)).
                term = this.DivI(this.MulI(term, half2), Num.Int((long)m * (m + n)));
                term = new Num(-term.M, term.S);
                if (term.IsZero)
                {
                    break;
                }

                sum = Add(sum, term);
            }
            return new Num(sign * sum.M, sum.S);
        }

        private static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0)
            {
                return s;
            }

            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
                char c = s[++i];
                sb.Append(c switch { 'n' => '\n', 't' => '\t', 'r' => '\r', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'v' => '\v', '\\' => '\\', _ => c });
            }
            return sb.ToString();
        }
    }

    // ---- command entry point -----------------------------------------------

    private static int Run(CommandContext ctx)
    {
        bool mathlib = false;
        var files = new List<string>();
        foreach (var a in ctx.Args)
        {
            if (a == "-l" || a == "--mathlib")
            {
                mathlib = true;
            }
            else if (a is "-q" or "--quiet" or "-s" or "--standard" or "-w" or "--warn" or "-i" or "--interactive") { }
            else if (a.StartsWith('-') && a.Length > 1 && a != "-")
            {
                ctx.Stderr.WriteLine($"bc: unknown option {a}");
            }
            else
            {
                files.Add(a);
            }
        }

        string source;
        if (files.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var f in files)
            {
                if (f == "-") { sb.Append(ctx.StdinText); continue; }
                string text;
                try { text = ctx.Fs.ReadAllText(ctx.ResolvePath(f)); }
                catch (ShellException e) { ctx.Stderr.WriteLine($"bc: {f}: {e.Message[(e.Message.LastIndexOf(':') + 2)..]}"); return 1; }
                ctx.TakeInput(text.Length, streams: false); // bc keeps every file it reads, as one program.
                sb.Append(text).Append('\n');
            }
            source = sb.ToString();
        }
        else
        {
            source = ctx.StdinText;
        }

        var o = new Out(ctx.Stdout);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
        cts.CancelAfter(s_timeLimit);
        var eval = new Eval(o, mathlib, cts.Token) { Err = ctx.Stderr };
        try
        {
            var prog = new Parser(Tokenize(source)).Program();
            eval.Run(prog);
            return 0;
        }
        catch (Halt) { return 0; }
        catch (BcParse e) { ctx.Stderr.WriteLine(e.Message); return 0; } // GNU prints a syntax error and exits with 0 when reading a pipe.
        catch (BcLimit e) { ctx.Stderr.WriteLine(e.Message); return 1; }
        catch (OperationCanceledException) when (!ctx.CancellationToken.IsCancellationRequested)
        {
            ctx.Stderr.WriteLine("bc: computation stopped: exceeded the 5 s limit (lower scale or use smaller operands)");
            return 1;
        }
    }
}

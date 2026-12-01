// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Topwater.Parsing;

/// <summary>
/// The exception that is thrown when a command line does not parse.
/// </summary>
/// <param name="message">The syntax error, worded as bash words it.</param>
public sealed class ParseException(string message) : Exception(message)
{
    /// <summary>
    /// Gets or sets the line that the error is on (0 when not known yet). For an unexpected token, <see cref="SourceLine"/> is
    /// the source line that bash echoes.
    /// </summary>
    internal int Line { get; set; }
    internal string? SourceLine { get; set; }
    /// <summary>
    /// Gets a value indicating whether the input ended where a keyword was still expected.
    /// </summary>
    internal bool AtEof { get; init; }
}

internal abstract record WordPart(bool Quoted);
internal sealed record LiteralPart(string Text, bool Quoted) : WordPart(Quoted)
{
    /// <summary>
    /// Gets a value indicating whether the text was quoted outside double quotes (<c>'...'</c>, <c>\x</c>, <c>$'...'</c>), and so is
    /// not part of a double-quoted string.
    /// </summary>
    public bool Verbatim { get; init; }
}
/// <summary>
/// A <c>$name</c> or <c>${expr}</c>, where expr may contain operators such as <c>:-</c> or <c>%%</c>.
/// </summary>
internal sealed record VariablePart(string Name, bool Quoted) : WordPart(Quoted);
internal sealed record CommandSubPart(string Source, bool Quoted) : WordPart(Quoted);
internal sealed record ArithPart(string Expr, bool Quoted) : WordPart(Quoted);
/// <summary>
/// A <c>&lt;(cmd)</c>, which is replaced by the path of a file that holds cmd's output.
/// </summary>
internal sealed record ProcSubPart(string Source) : WordPart(true);
/// <summary>
/// Unquoted text that came out of an expansion (the word of <c>${x:-a b}</c>). It is split and globbed like an expansion.
/// </summary>
internal sealed record ExpandedTextPart(string Text) : WordPart(false);
/// <summary>
/// The <c>(a b c)</c> of <c>name=(a b c)</c>: its source text, which is expanded when the assignment runs.
/// </summary>
internal sealed record ArrayLiteralPart(string Source) : WordPart(false);

/// <summary>
/// An assignment: <c>name=value</c>, <c>name[Index]=value</c> or <c>name=(Elements)</c>. Append means <c>+=</c> on an array or
/// an element.
/// </summary>
internal sealed record Assignment(string Name, Word Value)
{
    public Word? Index { get; init; }
    public string? Elements { get; init; }
    public bool Append { get; init; }
}

internal sealed record Word(IReadOnlyList<WordPart> Parts)
{
    public static Word Lit(string text) => new([new LiteralPart(text, false)]);
    public bool Is(string text) => this.Parts is [LiteralPart { Quoted: false } l] && l.Text == text;
    public string? UnquotedLiteral => this.Parts is [LiteralPart { Quoted: false } l] ? l.Text : null;
    public override string ToString() => string.Concat(this.Parts.Select(p => p switch
    {
        LiteralPart l => l.Text,
        VariablePart v => "${" + v.Name + "}",
        CommandSubPart c => "$(" + c.Source + ")",
        ArithPart a => "$((" + a.Expr + "))",
        ProcSubPart ps => "<(" + ps.Source + ")",
        ArrayLiteralPart al => "(" + al.Source + ")",
        _ => ""
    }));
}

internal sealed class HereDoc(string delimiter, bool expand, bool stripTabs)
{
    public string Delimiter { get; } = delimiter;
    public bool Expand { get; } = expand;
    public bool StripTabs { get; } = stripTabs;
    public Word Body { get; set; } = new([new LiteralPart("", true)]);
}

internal sealed record Redirect(int Fd, string Op, Word? Target, HereDoc? Here)
{
    /// <summary>
    /// Gets the variable of <c>{name}>file</c>, in which the shell stores the file descriptor that it picks.
    /// </summary>
    public string? FdVariable { get; init; }
}

internal abstract record Command
{
    public List<Redirect> Redirects { get; init; } = [];
    /// <summary>
    /// Gets the line that bash names in this command's own errors (a failed redirection, <c>(( ))</c>, <c>[[ ]]</c>), or 0 for none.
    /// </summary>
    public int Line { get; init; }
}
internal sealed record SimpleCommand(List<Assignment> Assignments, List<Word> Words) : Command;
internal sealed record GroupCommand(Script Body, bool Subshell) : Command;
internal sealed record IfCommand(List<(Script Cond, Script Body)> Branches, Script? Else) : Command;
internal sealed record LoopCommand(Script Cond, Script Body, bool Until) : Command;
internal sealed record ForCommand(string Var, List<Word>? Items, Script Body) : Command
{
    /// <summary>
    /// Gets a value indicating whether this is a select menu rather than a for loop.
    /// </summary>
    public bool Select { get; init; }
}
internal sealed record ArithForCommand(string Init, string Cond, string Step, Script Body) : Command;
/// <summary>
/// A case statement. Each clause's terminator is <c>;;</c>, <c>;&amp;</c> (fall through to the next body) or <c>;;&amp;</c>
/// (keep testing patterns).
/// </summary>
internal sealed record CaseCommand(Word Subject, List<(List<Word> Patterns, Script Body, string Terminator)> Clauses) : Command;
internal sealed record FunctionDef(string Name, Command Body) : Command
{
    /// <summary>
    /// Gets the body as written, for <c>declare -f</c>.
    /// </summary>
    public string Source { get; init; } = "";
}
internal sealed record ArithCommand(string Expr) : Command;
/// <summary>
/// A <c>[[ ... ]]</c> command. Operands are words, and operators (<c>&amp;&amp; || ! ( ) ==</c> and so on) are unquoted literal words.
/// </summary>
internal sealed record CondCommand(List<Word> Items) : Command;

internal sealed record Pipeline(List<Command> Commands, bool Negate)
{
    /// <summary>
    /// Gets a value indicating whether this is <c>time [-p] pipeline</c>, which reports how long the pipeline took on the shell's
    /// standard error.
    /// </summary>
    public bool Timed { get; init; }
    public bool PosixTime { get; init; }
}
internal sealed record AndOr(Pipeline First, List<(string Op, Pipeline Next)> Rest)
{
    /// <summary>
    /// Gets a value indicating whether the list ended with <c>&amp;</c>. It then runs (to completion, in order) as a background
    /// job in a subshell.
    /// </summary>
    public bool Background { get; init; }
}
internal sealed record Script(List<AndOr> Items);

internal enum TokenKind { Word, Op, Redirect, Arith }

internal sealed record Token(TokenKind Kind, string Op = "", Word? Word = null, Redirect? Redirect = null)
{
    public int Line { get; init; }
    public int EndLine { get; init; }
    public int Start { get; init; }
    public int End { get; init; }
    public override string ToString() => this.Kind switch
    {
        TokenKind.Word => this.Word!.ToString(),
        TokenKind.Op => this.Op == "\n" ? "newline" : this.Op,
        TokenKind.Arith => "((",
        _ => this.Redirect!.Op,
    };
}

/// <summary>
/// A clean-room lexer for a practical subset of POSIX sh and bash syntax.
/// </summary>
internal sealed class Lexer(string s, int firstLine = 1)
{
    private int _i;
    private readonly List<HereDoc> _pending = [];

    private char Peek(int o = 0) => this._i + o < s.Length ? s[this._i + o] : '\0';

    private int _linePos, _line = firstLine;

    /// <summary>
    /// Gets the 1-based line of position <paramref name="pos"/>. Positions only move forward, so this counts incrementally.
    /// </summary>
    private int LineAt(int pos)
    {
        for (; this._linePos < pos && this._linePos < s.Length; this._linePos++)
        {
            if (s[this._linePos] == '\n')
            {
                this._line++;
            }
        }

        return this._line;
    }

    public List<Token> Lex()
    {
        var tokens = new List<Token>();
        while (true)
        {
            while (this.Peek() is ' ' or '\t' or '\r')
            {
                this._i++;
            }

            if (this.Peek() == '\\' && this.Peek(1) == '\n') { this._i += 2; continue; }
            if (this._i >= s.Length)
            {
                break;
            }

            int count = tokens.Count, start = this._i;
            try { this.LexOne(tokens); }
            catch (ParseException e) when (e.Line == 0) { e.Line = this.LineAt(start); throw; }
            if (tokens.Count > count)
            {
                tokens[count] = tokens[count] with { Line = this.LineAt(start), EndLine = this.LineAt(this._i), Start = start, End = this._i };
            }
        }
        this.ReadHereDocBodies(); // A heredoc on the last line with no trailing newline has an empty body.
        return tokens;
    }

    /// <summary>
    /// Gets a value indicating whether a word here can be an assignment: at the start of a command or after another assignment.
    /// </summary>
    private static bool CommandPosition(List<Token> tokens) =>
        tokens.Count == 0 || tokens[^1].Kind is TokenKind.Op or TokenKind.Arith
        || tokens[^1].Word is { } w && (Parser.TryAssignment(w) != null || w.UnquotedLiteral is "then" or "do" or "else" or "elif" or "if" or "while" or "until" or "{" or "!" or "time");

    private void LexOne(List<Token> tokens)
    {
        {
            char c = s[this._i];
            if (c == '#') { while (this._i < s.Length && s[this._i] != '\n') { this._i++; } return; }
            if (c == '\n') { this._i++; tokens.Add(new(TokenKind.Op, "\n")); this.ReadHereDocBodies(); return; }
            if (char.IsDigit(c))
            {
                int j = this._i;
                while (j < s.Length && char.IsDigit(s[j]))
                {
                    j++;
                }

                if (j < s.Length && s[j] is '>' or '<') { int fd = int.Parse(s[this._i..j]); this._i = j; tokens.Add(this.LexRedirect(fd)); return; }
            }
            if (c == '{' && s.IndexOf('}', this._i) is var brace and > 0 && brace + 1 < s.Length && s[brace + 1] is '>' or '<'
                && Parser.IsName(s[(this._i + 1)..brace]))
            {
                var name = s[(this._i + 1)..brace];
                this._i = brace + 1;
                var t = this.LexRedirect(10);
                tokens.Add(t with { Redirect = t.Redirect! with { FdVariable = name } });
                return;
            }
            if (c == '&' && this.Peek(1) == '>')
            {
                this._i += 2;
                bool append = this.Peek() == '>';
                if (append)
                {
                    this._i++;
                }

                tokens.Add(new(TokenKind.Redirect, Redirect: new(1, append ? "&>>" : "&>", null, null)));
                return;
            }
            if (tokens.Count > 0 && tokens[^1] is { Kind: TokenKind.Word } prev && prev.Word!.Is("=~"))
            {
                tokens.Add(new(TokenKind.Word, Word: this.LexWord(regex: true)));
                return;
            }
            if (c == '<' && this.Peek(1) == '(') { tokens.Add(new(TokenKind.Word, Word: this.LexWord())); return; }
            if (c == '>' && this.Peek(1) == '(')
            {
                throw new ParseException(CommandSpec.Diagnostics.ProcessSubstitution);
            }

            if (c is '>' or '<') { tokens.Add(this.LexRedirect(c == '>' ? 1 : 0)); return; }
            if (c == '(' && this.Peek(1) == '(' && this.FindArithClose(this._i + 2) is var close and >= 0)
            {
                tokens.Add(new(TokenKind.Arith, s[(this._i + 2)..close]));
                this._i = close + 2;
                return;
            }
            if (c == ';' && this.Peek(1) == '&' || c == ';' && this.Peek(1) == ';' && this.Peek(2) == '&') // The case fall-through terminators.
            {
                var op = this.Peek(1) == '&' ? ";&" : ";;&";
                this._i += op.Length;
                tokens.Add(new(TokenKind.Op, op));
                return;
            }
            if ((c == '&' && this.Peek(1) == '&') || (c == '|' && this.Peek(1) == '|') || (c == ';' && this.Peek(1) == ';'))
            {
                this._i += 2;
                tokens.Add(new(TokenKind.Op, new string(c, 2)));
                return;
            }
            if (c is '|' or '&' or ';' or '(' or ')') { this._i++; tokens.Add(new(TokenKind.Op, c.ToString())); return; }
            tokens.Add(new(TokenKind.Word, Word: this.LexWord(subscript: CommandPosition(tokens))));
        }
    }

    /// <summary>
    /// Finds the index of the <c>))</c> that closes an arithmetic expression whose body starts at <paramref name="k"/>, or -1.
    /// </summary>
    private int FindArithClose(int k)
    {
        int depth = 0;
        for (; k < s.Length; k++)
        {
            if (s[k] == '(')
            {
                depth++;
            }
            else if (s[k] == ')')
            {
                if (depth > 0) { depth--; continue; }
                return k + 1 < s.Length && s[k + 1] == ')' ? k : -1;
            }
        }
        return -1;
    }

    private Token LexRedirect(int fd)
    {
        string op;
        if (s[this._i] == '<')
        {
            if (string.CompareOrdinal(s, this._i, "<<<", 0, 3) == 0)
            {
                op = "<<<";
            }
            else if (string.CompareOrdinal(s, this._i, "<<-", 0, 3) == 0)
            {
                op = "<<-";
            }
            else if (this.Peek(1) == '<')
            {
                op = "<<";
            }
            else if (this.Peek(1) == '&')
            {
                op = "<&";
            }
            else
            {
                op = "<";
            }
        }
        else if (this.Peek(1) == '>')
        {
            op = ">>";
        }
        else if (this.Peek(1) == '&')
        {
            op = ">&";
        }
        else if (this.Peek(1) == '|')
        {
            op = ">|";
        }
        else
        {
            op = ">";
        }

        this._i += op.Length;

        if (op is "<<" or "<<-")
        {
            while (this.Peek() is ' ' or '\t')
            {
                this._i++;
            }

            if (this._i >= s.Length || "\n;|&<>()".Contains(s[this._i]))
            {
                throw new ParseException(CommandSpec.Format(CommandSpec.Diagnostics.UnexpectedToken, ("token", "newline")));
            }

            var w = this.LexWord();
            var doc = new HereDoc(string.Concat(w.Parts.OfType<LiteralPart>().Select(p => p.Text)), !w.Parts.Any(p => p.Quoted), op == "<<-");
            this._pending.Add(doc);
            return new(TokenKind.Redirect, Redirect: new(fd, "<<", null, doc));
        }
        return new(TokenKind.Redirect, Redirect: new(fd, op, null, null));
    }

    private void ReadHereDocBodies()
    {
        foreach (var doc in this._pending)
        {
            var body = new StringBuilder();
            while (this._i < s.Length)
            {
                int end = s.IndexOf('\n', this._i);
                string line = end < 0 ? s[this._i..] : s[this._i..end];
                this._i = end < 0 ? s.Length : end + 1;
                if (doc.StripTabs)
                {
                    line = line.TrimStart('\t');
                }

                if (line.TrimEnd('\r') == doc.Delimiter)
                {
                    break;
                }

                body.Append(line).Append('\n');
            }
            doc.Body = doc.Expand
                ? new Word(new Lexer(body.ToString()).LexQuoted(terminator: null))
                : new Word([new LiteralPart(body.ToString(), true)]);
        }
        this._pending.Clear();
    }

    /// <summary>
    /// At the start of an assignment word <c>name[sub]=</c>, finds the index of the subscript's closing bracket; otherwise,
    /// returns -1. Bash lets the subscript hold spaces there: <c>a[i + 1]=x</c>.
    /// </summary>
    private int SubscriptEnd()
    {
        int k = this._i;
        if (k >= s.Length || !(char.IsLetter(s[k]) || s[k] == '_'))
        {
            return -1;
        }

        while (k < s.Length && (char.IsLetterOrDigit(s[k]) || s[k] == '_'))
        {
            k++;
        }

        if (k >= s.Length || s[k] != '[')
        {
            return -1;
        }

        for (int depth = 0; k < s.Length; k++)
        {
            switch (s[k])
            {
                case '\\': k++; break;
                case '\'': k = s.IndexOf('\'', k + 1); if (k < 0) { return -1; } break;
                case '"': for (k++; k < s.Length && s[k] != '"'; k++) { if (s[k] == '\\') { k++; } } break;
                case '\n': return -1;
                case '[': depth++; break;
                case ']':
                    if (--depth > 0)
                    {
                        break;
                    }

                    return k + 1 < s.Length && (s[k + 1] == '=' || s[k + 1] == '+' && k + 2 < s.Length && s[k + 2] == '=') ? k : -1;
            }
        }
        return -1;
    }

    /// <summary>
    /// Lexes one word.
    /// </summary>
    /// <param name="regex">
    /// Whether to lex the right side of <c>[[ x =~ re ]]</c>, where <c>( ) | &lt; &gt;</c> are part of the word.
    /// </param>
    /// <param name="subscript">
    /// Whether the word is in command position, where <c>name[a b]=v</c> is one assignment word.
    /// </param>
    /// <returns>The word.</returns>
    private Word LexWord(bool regex = false, bool subscript = false)
    {
        var parts = new List<WordPart>();
        var lit = new StringBuilder();
        int depth = 0, subscriptEnd = subscript ? this.SubscriptEnd() : -1;
        void Flush() { if (lit.Length > 0) { parts.Add(new LiteralPart(lit.ToString(), false)); lit.Clear(); } }

        while (this._i < s.Length)
        {
            char c = s[this._i];
            if (c == '<' && this.Peek(1) == '(')
            {
                Flush();
                int close = this.FindClose(this._i + 2);
                parts.Add(new ProcSubPart(s[(this._i + 2)..close]));
                this._i = close + 1;
                continue;
            }
            // name=( ... ) and name+=( ... ) are an array literal, kept as text until the assignment runs.
            if (c == '(' && !regex && parts.Count == 0 && lit.Length > 1 && lit[^1] == '='
                && Parser.IsName(lit.ToString(0, lit.Length - 1).TrimEnd('+')))
            {
                Flush();
                int end = this.FindClose(this._i + 1);
                parts.Add(new ArrayLiteralPart(s[(this._i + 1)..end]));
                this._i = end + 1;
                continue;
            }
            // With extglob, @(a|b) !(x) *(x) +(x) ?(x) are one word; only `!(` at the start of a command is not.
            if (c == '(' && !regex && lit.Length > 0 && lit[^1] is '@' or '!' or '*' or '+' or '?' && !(subscript && parts.Count == 0 && lit.ToString() == "!"))
            {
                int end = this.FindClose(this._i + 1);
                lit.Append(s, this._i, end + 1 - this._i);
                this._i = end + 1;
                continue;
            }
            if (regex && c is '(' or ')')
            {
                depth += c == '(' ? 1 : -1;
                if (depth < 0)
                {
                    break;
                }
            }
            if (c is ' ' or '\t' or '\r' or '\n' or '|' or '&' or ';' or '(' or ')' or '<' or '>'
                && !(regex && (c is '(' or ')' or '|' or '<' or '>' || (depth > 0 && c is ' ' or '\t')))
                && !(this._i < subscriptEnd && c is ' ' or '\t'))
            {
                break;
            }

            switch (c)
            {
                case '\\':
                    if (this._i + 1 >= s.Length) { lit.Append('\\'); this._i++; break; }
                    if (s[this._i + 1] == '\n') { this._i += 2; break; }
                    Flush(); parts.Add(new LiteralPart(s[this._i + 1].ToString(), true) { Verbatim = true }); this._i += 2;
                    break;
                case '\'':
                    Flush();
                    int j = s.IndexOf('\'', this._i + 1);
                    if (j < 0)
                    {
                        throw new ParseException(CommandSpec.Diagnostics.EofSingleQuote);
                    }

                    parts.Add(new LiteralPart(s[(this._i + 1)..j], true) { Verbatim = true });
                    this._i = j + 1;
                    break;
                case '"':
                    Flush(); this._i++;
                    parts.AddRange(this.LexQuoted('"'));
                    break;
                case '$' when this.Peek(1) == '\'':
                    Flush(); parts.Add(new LiteralPart(this.LexAnsiC(), true) { Verbatim = true });
                    break;
                case '$' when this.Peek(1) == '"': // $"..." (locale translation) is just "...".
                    Flush(); this._i += 2;
                    parts.AddRange(this.LexQuoted('"'));
                    break;
                case '$':
                    Flush(); parts.Add(this.LexDollar(false));
                    break;
                case '`':
                    Flush(); parts.Add(this.LexBacktick(false));
                    break;
                default:
                    lit.Append(c); this._i++;
                    break;
            }
        }
        Flush();
        return new Word(parts);
    }

    /// <summary>
    /// Lexes <c>$'...'</c>, decoding its backslash escapes (<c>\n</c>, <c>\t</c>, <c>\x41</c>, <c>\u00e9</c>, <c>\0NN</c>,
    /// <c>\'</c> and so on).
    /// </summary>
    private string LexAnsiC()
    {
        int i = this._i + 2;
        var sb = new StringBuilder();
        static bool IsOct(char ch) => ch is >= '0' and <= '7';
        while (i < s.Length && s[i] != '\'')
        {
            char c = s[i];
            if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); i++; continue; }
            char n = s[i + 1];
            i += 2;
            switch (n)
            {
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 'e' or 'E': sb.Append('\u001b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'v': sb.Append('\v'); break;
                case '\\' or '\'' or '"' or '?': sb.Append(n); break;
                case >= '0' and <= '7':
                    int j = i - 1;
                    while (j < s.Length && j < i + 2 && IsOct(s[j]))
                    {
                        j++;
                    }

                    int b = Convert.ToInt32(s[(i - 1)..j], 8) & 0xFF;
                    sb.Append(b < 0x80 ? (char)b : (char)(0xDC00 + b)); // A raw byte (ByteText), as \xHH.
                    i = j;
                    if (sb[^1] == '\0')
                    {
                        SkipToQuote(ref i, sb);
                    }

                    break;
                case 'x' or 'u' or 'U':
                    int limit = n == 'x' ? 2 : n == 'u' ? 4 : 8, k = i;
                    while (k < s.Length && k < i + limit && Uri.IsHexDigit(s[k]))
                    {
                        k++;
                    }

                    if (k == i) { sb.Append('\\').Append(n); break; }
                    long code = Convert.ToInt64(s[i..k], 16);
                    sb.Append(n == 'x' && code >= 0x80 ? ((char)(0xDC00 + code)).ToString() // \xHH is a byte, not a character (ByteText).
                        : code <= 0x10FFFF && code is < 0xD800 or > 0xDFFF ? char.ConvertFromUtf32((int)code) : "\uFFFD");
                    i = k;
                    if (code == 0)
                    {
                        SkipToQuote(ref i, sb);
                    }

                    break;
                case 'c' when i < s.Length:
                    sb.Append((char)(char.ToUpperInvariant(s[i]) ^ 0x40));
                    i++;
                    break;
                default: sb.Append('\\').Append(n); break;
            }
        }
        if (i >= s.Length)
        {
            throw new ParseException(CommandSpec.Diagnostics.EofSingleQuote);
        }

        this._i = i + 1;
        return ByteText.Rejoin(sb.ToString());

        // Bash strings cannot hold a NUL, so $'a\0b' is just "a".
        void SkipToQuote(ref int at, StringBuilder text)
        {
            text.Length--;
            while (at < s.Length && s[at] != '\'')
            {
                at += s[at] == '\\' ? 2 : 1;
            }
        }
    }

    /// <summary>
    /// Lexes double-quoted text (when <paramref name="terminator"/> is <c>"</c>), or a heredoc body or <c>${...}</c> argument
    /// (when it is <see langword="null"/>).
    /// </summary>
    /// <param name="terminator">The character that ends the text, or <see langword="null"/> to read to the end.</param>
    /// <returns>The parts of the text.</returns>
    public List<WordPart> LexQuoted(char? terminator)
    {
        var parts = new List<WordPart>();
        var sb = new StringBuilder();
        void Flush() { if (sb.Length > 0) { parts.Add(new LiteralPart(sb.ToString(), true)); sb.Clear(); } }

        while (this._i < s.Length && s[this._i] != terminator)
        {
            char c = s[this._i];
            if (c == '\\' && this._i + 1 < s.Length && (s[this._i + 1] is '$' or '`' or '\\' or '\n' || s[this._i + 1] == terminator))
            {
                if (s[this._i + 1] != '\n')
                {
                    sb.Append(s[this._i + 1]);
                }

                this._i += 2;
            }
            else if (c == '$') { Flush(); parts.Add(this.LexDollar(true)); }
            else if (c == '`') { Flush(); parts.Add(this.LexBacktick(true)); }
            else { sb.Append(c); this._i++; }
        }
        if (terminator != null)
        {
            if (this._i >= s.Length)
            {
                throw new ParseException(CommandSpec.Format(CommandSpec.Diagnostics.EofMatching, ("terminator", terminator.Value.ToString())));
            }

            this._i++;
        }
        Flush();
        if (parts.Count == 0)
        {
            parts.Add(new LiteralPart("", true)); // "" is still an argument.
        }

        return parts;
    }

    /// <summary>
    /// Lexes the word inside <c>${x op word}</c>.
    /// </summary>
    /// <remarks>
    /// Quotes and backslashes in the word quote (so <c>"$v"</c> in a pattern is literal); inside an outer <c>"..."</c>, a
    /// <c>'</c> is an ordinary character. Parts are marked quoted only where the word itself quotes them.
    /// </remarks>
    /// <param name="inDouble">Whether the expansion is inside double quotes.</param>
    /// <returns>The parts of the word.</returns>
    public List<WordPart> LexParamWord(bool inDouble)
    {
        var parts = new List<WordPart>();
        var sb = new StringBuilder();
        void Flush() { if (sb.Length > 0) { parts.Add(new LiteralPart(sb.ToString(), false)); sb.Clear(); } }
        while (this._i < s.Length)
        {
            char c = s[this._i];
            if (c == '\\' && this._i + 1 < s.Length)
            {
                char n = s[this._i + 1];
                if (n == '\n') { this._i += 2; continue; }
                // In double quotes, only \$ \` \" \\ \} escape (and \& in a replacement); elsewhere, any character does.
                if (inDouble && n is not ('$' or '`' or '"' or '\\' or '}' or '&')) { sb.Append(c); this._i++; continue; }
                Flush(); parts.Add(new LiteralPart(n.ToString(), true)); this._i += 2;
            }
            else if (c == '\'' && !inDouble)
            {
                Flush();
                int j = s.IndexOf('\'', this._i + 1);
                if (j < 0)
                {
                    throw new ParseException(CommandSpec.Diagnostics.EofSingleQuote);
                }

                parts.Add(new LiteralPart(s[(this._i + 1)..j], true));
                this._i = j + 1;
            }
            else if (c == '"') { Flush(); this._i++; parts.AddRange(this.LexQuoted('"')); }
            else if (c == '$' && this.Peek(1) == '\'') { Flush(); parts.Add(new LiteralPart(this.LexAnsiC(), true)); }
            else if (c == '$') { Flush(); parts.Add(this.LexDollar(false)); }
            else if (c == '`') { Flush(); parts.Add(this.LexBacktick(false)); }
            else { sb.Append(c); this._i++; }
        }
        Flush();
        if (parts.Count == 0)
        {
            parts.Add(new LiteralPart("", false));
        }

        return parts;
    }

    private WordPart LexDollar(bool quoted)
    {
        char n = this.Peek(1);
        if (n == '(')
        {
            if (this.Peek(2) == '(' && this.FindArithClose(this._i + 3) is var ac and >= 0)
            {
                var expr = s[(this._i + 3)..ac];
                this._i = ac + 2;
                return new ArithPart(expr, quoted);
            }
            int close = this.FindClose(this._i + 2);
            var src = s[(this._i + 2)..close];
            this._i = close + 1;
            return new CommandSubPart(src, quoted);
        }
        if (n == '[') // $[expr] is the old spelling of $((expr)).
        {
            int depth = 0, k = this._i + 1;
            for (; k < s.Length; k++)
            {
                if (s[k] == '[')
                {
                    depth++;
                }
                else if (s[k] == ']' && --depth == 0)
                {
                    break;
                }
            }

            if (k >= s.Length)
            {
                throw new ParseException(CommandSpec.Diagnostics.EofBracket);
            }

            var expr = s[(this._i + 2)..k];
            this._i = k + 1;
            return new ArithPart(expr, quoted);
        }
        if (n == '{')
        {
            int depth = 0, k = this._i + 2;
            for (; k < s.Length; k++)
            {
                if (s[k] == '\\') { k++; continue; }
                if (s[k] == '{')
                {
                    depth++;
                }
                else if (s[k] == '}') { if (depth == 0) { break; } depth--; }
            }
            if (k >= s.Length)
            {
                throw new ParseException(CommandSpec.Diagnostics.EofBrace);
            }

            var name = s[(this._i + 2)..k];
            this._i = k + 1;
            return new VariablePart(name, quoted);
        }
        if (char.IsLetter(n) || n == '_')
        {
            int j = this._i + 1;
            while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_'))
            {
                j++;
            }

            var name = s[(this._i + 1)..j];
            this._i = j;
            return new VariablePart(name, quoted);
        }
        if (n is '?' or '$' or '#' or '!' or '@' or '*' or '-' || char.IsDigit(n))
        {
            this._i += 2;
            return new VariablePart(n.ToString(), quoted);
        }
        this._i++;
        return new LiteralPart("$", quoted);
    }

    private WordPart LexBacktick(bool quoted)
    {
        var sb = new StringBuilder();
        int j = this._i + 1;
        for (; j < s.Length && s[j] != '`'; j++)
        {
            if (s[j] == '\\' && j + 1 < s.Length && s[j + 1] is '`' or '\\' or '$')
            {
                j++;
            }

            sb.Append(s[j]);
        }
        if (j >= s.Length)
        {
            throw new ParseException(CommandSpec.Diagnostics.EofBacktick);
        }

        this._i = j + 1;
        return new CommandSubPart(sb.ToString(), quoted);
    }

    /// <summary>
    /// Finds the index of the <c>)</c> that closes a <c>$(</c> whose body starts at <paramref name="k"/>.
    /// </summary>
    private int FindClose(int k)
    {
        int depth = 1, from = k;
        // A case statement's patterns end in an unmatched ')'. The states are 0 = awaiting `in`, 1 = in patterns, 2 = in a body.
        var cases = new Stack<int>();
        bool Keyword(int at, string w) => string.CompareOrdinal(s, at, w, 0, w.Length) == 0 && (at == from || " \t\n;|&()".Contains(s[at - 1]))
            && (at + w.Length >= s.Length || " \t\n;|&()".Contains(s[at + w.Length]));
        for (; k < s.Length; k++)
        {
            if (char.IsLetter(s[k]))
            {
                if (Keyword(k, "case"))
                {
                    cases.Push(0);
                }
                else if (cases.Count > 0 && cases.Peek() == 0 && Keyword(k, "in")) { cases.Pop(); cases.Push(1); }
                else if (cases.Count > 0 && Keyword(k, "esac"))
                {
                    cases.Pop();
                }
                else { while (k + 1 < s.Length && char.IsLetterOrDigit(s[k + 1])) { k++; } continue; }
                while (k + 1 < s.Length && char.IsLetter(s[k + 1]))
                {
                    k++;
                }

                continue;
            }
            if (cases.Count > 0 && cases.Peek() == 1 && s[k] is '(' or ')')
            {
                if (s[k] == ')') { cases.Pop(); cases.Push(2); }
                continue;
            }
            if (cases.Count > 0 && cases.Peek() == 2 && s[k] == ';' && k + 1 < s.Length && s[k + 1] is ';' or '&') { cases.Pop(); cases.Push(1); k++; continue; }
            switch (s[k])
            {
                case '\\': k++; break;
                case '\'': k = s.IndexOf('\'', k + 1); if (k < 0) { k = s.Length; } break;
                case '"':
                    for (k++; k < s.Length && s[k] != '"'; k++)
                    {
                        if (s[k] == '\\')
                        {
                            k++;
                        }
                    }

                    break;
                case '(': depth++; break;
                case ')': if (--depth == 0) { return k; } break;
                case '<' when k + 2 < s.Length && s[k + 1] == '<' && s[k + 2] != '<' && (k == 0 || s[k - 1] != '<'):
                    k = this.SkipHereDoc(k + 2) - 1; // Its body is text, so quotes and parentheses in it mean nothing.
                    break;
            }
        }
        throw new ParseException(CommandSpec.Diagnostics.EofParen);
    }

    /// <summary>
    /// From just after a <c>&lt;&lt;</c>, returns the index after the heredoc's closing delimiter line.
    /// </summary>
    private int SkipHereDoc(int k)
    {
        bool stripTabs = k < s.Length && s[k] == '-';
        if (stripTabs)
        {
            k++;
        }

        while (k < s.Length && s[k] is ' ' or '\t')
        {
            k++;
        }

        int start = k;
        while (k < s.Length && !char.IsWhiteSpace(s[k]) && s[k] is not (')' or ';' or '|' or '&'))
        {
            k++;
        }

        var delimiter = s[start..k].Replace("'", "").Replace("\"", "").Replace("\\", "");
        int line = s.IndexOf('\n', k);
        if (delimiter.Length == 0 || line < 0)
        {
            return k;
        }

        for (int from = line + 1; from <= s.Length;)
        {
            int end = s.IndexOf('\n', from);
            if (end < 0)
            {
                end = s.Length;
            }

            var text = s[from..end];
            if ((stripTabs ? text.TrimStart('\t') : text) == delimiter)
            {
                return end;
            }

            from = end + 1;
        }
        return s.Length;
    }
}

internal sealed class Parser
{
    private static readonly HashSet<string> s_reserved = ["then", "elif", "else", "fi", "do", "done", "esac", "in"];
    private static readonly HashSet<string> s_condBinary = ["==", "=", "!=", "=~", "<", ">", "-eq", "-ne", "-lt", "-le", "-gt", "-ge", "-nt", "-ot", "-ef"];

    private readonly List<Token> _t;
    private readonly string _src;
    private int _p;
    private int _commandDepth;

    /// <summary>
    /// The deepest that compound commands may nest in one script.
    /// </summary>
    private const int MaxCommandDepth = 1000;

    private Parser(List<Token> tokens, string source) { this._t = tokens; this._src = source; }

    /// <summary>
    /// Parses a script.
    /// </summary>
    /// <param name="source">The script's source text.</param>
    /// <param name="firstLine">
    /// The line number of the source's first line. <c>eval</c> and <c>$(...)</c> count on from the line they are on.
    /// </param>
    /// <returns>The parsed script.</returns>
    /// <exception cref="ParseException">The source does not parse.</exception>
    public static Script Parse(string source, int firstLine = 1)
    {
        var p = new Parser(new Lexer(source, firstLine).Lex(), source);
        try
        {
            var script = p.ParseScript();
            if (p._p < p._t.Count)
            {
                throw p.Unexpected();
            }

            return script;
        }
        catch (ParseException e) when (e.Line == 0)
        {
            if (p.Cur is { } t) { e.Line = t.Line; e.SourceLine = source.Split('\n')[t.Line - firstLine]; }
            else
            {
                e.Line = firstLine + source.Count(c => c == '\n') + (source.EndsWith('\n') ? 0 : 1);
            }

            throw;
        }
    }

    /// <summary>
    /// Lexes a string into plain words. It is used for alias values.
    /// </summary>
    /// <param name="source">The text to lex.</param>
    /// <returns>The words.</returns>
    public static List<Word> ParseWords(string source) =>
        new Lexer(source).Lex().Where(t => t.Kind == TokenKind.Word).Select(t => t.Word!).ToList();

    private Token? Cur => this._p < this._t.Count ? this._t[this._p] : null;
    private Token? At(int o) => this._p + o < this._t.Count ? this._t[this._p + o] : null;
    private bool IsOp(string op) => this.Cur is { Kind: TokenKind.Op } t && t.Op == op;
    private bool IsWord(string w) => this.Cur is { Kind: TokenKind.Word } t && t.Word!.Is(w);
    private void SkipNewlines()
    {
        while (this.IsOp("\n"))
        {
            this._p++;
        }
    }
    private void SkipSeparators()
    {
        while (this.IsOp("\n") || this.IsOp(";"))
        {
            this._p++;
        }
    }
    private ParseException Unexpected() => new(CommandSpec.Format(CommandSpec.Diagnostics.UnexpectedToken, ("token", this.Cur?.ToString() ?? "newline")));

    private void Expect(string word)
    {
        if (!this.IsWord(word))
        {
            throw this.Cur == null ? new ParseException(CommandSpec.Diagnostics.UnexpectedEof) : this.Unexpected();
        }

        this._p++;
    }

    private bool AtTerminator(string[] terms) =>
        this.Cur is { Kind: TokenKind.Word } w && w.Word!.UnquotedLiteral is { } lit && terms.Contains(lit)
        || this.Cur is { Kind: TokenKind.Op } o && terms.Contains(o.Op);

    private Script ParseScript(params string[] terms)
    {
        var items = new List<AndOr>();
        while (true)
        {
            while (this.IsOp("\n") || this.IsOp(";") || this.IsOp("&"))
            {
                this._p++;
            }

            if (this.Cur == null || this.AtTerminator(terms))
            {
                break;
            }

            var item = this.ParseAndOr();
            items.Add(this.IsOp("&") ? item with { Background = true } : item);
            if (this.Cur == null || this.IsOp("\n") || this.IsOp(";") || this.IsOp("&"))
            {
                continue;
            }

            if (this.AtTerminator(terms))
            {
                break;
            }

            throw this.Unexpected();
        }
        return new Script(items);
    }

    private AndOr ParseAndOr()
    {
        var first = this.ParsePipeline();
        var rest = new List<(string, Pipeline)>();
        while (this.IsOp("&&") || this.IsOp("||"))
        {
            var op = this.Cur!.Op; this._p++;
            this.SkipNewlines();
            rest.Add((op, this.ParsePipeline()));
        }
        return new AndOr(first, rest);
    }

    private Pipeline ParsePipeline()
    {
        bool timed = false, posix = false;
        if (this.IsWord("time"))
        {
            timed = true;
            this._p++;
            if (this.IsWord("-p")) { posix = true; this._p++; }
            if (this.Cur == null || this.Cur.Kind == TokenKind.Op && this.Cur.Op is "\n" or ";" or "&" or "&&" or "||" or ")")
            {
                return new Pipeline([], false) { Timed = true, PosixTime = posix }; // `time` alone just reports.
            }
        }
        bool negate = false;
        if (this.IsWord("!")) { negate = true; this._p++; }
        var cmds = new List<Command> { this.ParseCommand() };
        while (this.IsOp("|"))
        {
            this._p++;
            this.SkipNewlines();
            cmds.Add(this.ParseCommand());
        }
        return new Pipeline(cmds, negate) { Timed = timed, PosixTime = posix };
    }

    // A compound command's line is where it starts, or where its redirections are.
    private Command WithRedirects(Command c, int line)
    {
        var r = this.ParseRedirects([]);
        return c with { Redirects = r.Count == 0 ? c.Redirects : r, Line = r.Count == 0 ? line : this._t[this._p - 1].EndLine };
    }

    private Command ParseCommand()
    {
        // A fixed cap, not only the stack check: a script nested thousands deep parses, but then takes many seconds to
        // unwind from the run-time nesting limit, past the call's time limit.
        if (this._commandDepth >= MaxCommandDepth)
        {
            throw new ParseException(CommandSpec.Diagnostics.NestedTooDeeply);
        }

        CallBudget.CheckStack(static () => new ParseException(CommandSpec.Diagnostics.NestedTooDeeply));

        this._commandDepth++;
        try
        {
            return this.ParseCommandCore();
        }
        finally
        {
            this._commandDepth--;
        }
    }

    private Command ParseCommandCore()
    {

        int start = this.Cur?.Line ?? 0;
        if (this.Cur is { Kind: TokenKind.Arith } arith) { this._p++; return this.WithRedirects(new ArithCommand(arith.Op), start); }
        if (this.IsOp("(") || this.IsWord("{"))
        {
            bool sub = this.IsOp("(");
            this._p++;
            var body = this.ParseScript(sub ? ")" : "}");
            if (sub ? !this.IsOp(")") : !this.IsWord("}"))
            {
                throw this.Cur == null ? new ParseException(CommandSpec.Diagnostics.UnexpectedEof) : this.Unexpected();
            }

            this._p++;
            return this.WithRedirects(new GroupCommand(body, sub), start);
        }
        if (this.Cur is { Kind: TokenKind.Word } kwTok && kwTok.Word!.UnquotedLiteral is { } kw)
        {
            switch (kw)
            {
                case "if": return this.WithRedirects(this.ParseIf(), start);
                case "while" or "until": return this.WithRedirects(this.ParseWhile(kw == "until"), start);
                case "for": return this.WithRedirects(this.ParseFor(), start);
                case "case": return this.WithRedirects(this.ParseCase(), start);
                case "function": return this.ParseFunction(true);
                case "[[": return this.WithRedirects(this.ParseCond(), start);
                case "select": return this.WithRedirects(this.ParseFor(select: true), start);
                case "coproc": throw new ParseException(CommandSpec.Diagnostics.Coproc);
            }
            if (s_reserved.Contains(kw) || kw == "}")
            {
                throw this.Unexpected();
            }

            if (this.At(1) is { Kind: TokenKind.Op, Op: "(" } && this.At(2) is { Kind: TokenKind.Op, Op: ")" })
            {
                return this.ParseFunction(false);
            }
        }

        int line = this.Cur?.Line ?? 0, first = this._p;
        var assignments = new List<Assignment>();
        var words = new List<Word>();
        var redirects = new List<Redirect>();
        while (this.Cur != null)
        {
            if (this.Cur.Kind == TokenKind.Redirect) { this.ParseRedirects(redirects); continue; }
            if (this.Cur.Kind != TokenKind.Word)
            {
                break;
            }

            var w = this.Cur.Word!;
            this._p++;
            if (words.Count == 0 && TryAssignment(w) is { } a) { assignments.Add(a); continue; }
            words.Add(w);
        }
        if (words.Count == 0 && assignments.Count == 0 && redirects.Count == 0)
        {
            throw this.Unexpected();
        }
        // Bash reports a command that spans lines at the line where its second word ends.
        return new SimpleCommand(assignments, words) { Redirects = redirects, Line = this._p > first ? Math.Max(line, this._t[Math.Min(first + 1, this._p - 1)].EndLine) : line };
    }

    /// <summary>
    /// Parses a compound command's list, which bash requires to hold at least one command (<c>if; then</c> is an error).
    /// </summary>
    private Script ParseList(params string[] terms)
    {
        var list = this.ParseScript(terms);
        if (list.Items.Count == 0 && this.Cur != null)
        {
            throw this.Unexpected();
        }

        return list;
    }

    private IfCommand ParseIf()
    {
        this._p++; // The if.
        var branches = new List<(Script, Script)>();
        var cond = this.ParseList("then");
        this.Expect("then");
        branches.Add((cond, this.ParseList("elif", "else", "fi")));
        Script? elseBody = null;
        while (true)
        {
            if (this.IsWord("elif"))
            {
                this._p++;
                cond = this.ParseList("then");
                this.Expect("then");
                branches.Add((cond, this.ParseList("elif", "else", "fi")));
                continue;
            }
            if (this.IsWord("else")) { this._p++; elseBody = this.ParseList("fi"); }
            break;
        }
        this.Expect("fi");
        return new IfCommand(branches, elseBody);
    }

    private LoopCommand ParseWhile(bool until)
    {
        this._p++;
        var cond = this.ParseList("do");
        this.Expect("do");
        var body = this.ParseList("done");
        this.Expect("done");
        return new LoopCommand(cond, body, until);
    }

    private Command ParseFor(bool select = false)
    {
        this._p++; // The for or select.
        if (!select && this.Cur is { Kind: TokenKind.Arith } arith)
        {
            this._p++;
            var parts = arith.Op.Split(';');
            if (parts.Length != 3)
            {
                throw new ParseException(CommandSpec.Diagnostics.ForArithmetic);
            }

            this.SkipSeparators();
            this.Expect("do");
            var b = this.ParseScript("done");
            this.Expect("done");
            return new ArithForCommand(parts[0].Trim(), parts[1].Trim(), parts[2].Trim(), b);
        }
        var name = this.Cur is { Kind: TokenKind.Word } nt && nt.Word!.UnquotedLiteral is { } n && IsName(n) ? n : throw this.Unexpected();
        this._p++;
        this.SkipNewlines();
        List<Word>? items = null;
        if (this.IsWord("in"))
        {
            this._p++;
            items = [];
            while (this.Cur is { Kind: TokenKind.Word } w) { items.Add(w.Word!); this._p++; }
        }
        this.SkipSeparators();
        this.Expect("do");
        var body = this.ParseScript("done");
        this.Expect("done");
        return new ForCommand(name, items, body) { Select = select };
    }

    private CaseCommand ParseCase()
    {
        this._p++; // The case.
        var subject = this.Cur is { Kind: TokenKind.Word } w ? w.Word! : throw this.Unexpected();
        this._p++;
        this.SkipNewlines();
        this.Expect("in");
        this.SkipNewlines();
        var clauses = new List<(List<Word>, Script, string)>();
        while (!this.IsWord("esac"))
        {
            if (this.Cur == null)
            {
                throw new ParseException(CommandSpec.Diagnostics.EofEsac) { AtEof = true };
            }

            if (this.IsOp("("))
            {
                this._p++;
            }

            var patterns = new List<Word>();
            while (true)
            {
                if (this.Cur is not { Kind: TokenKind.Word } pt)
                {
                    throw this.Unexpected();
                }

                patterns.Add(pt.Word!);
                this._p++;
                if (this.IsOp("|")) { this._p++; continue; }
                break;
            }
            if (!this.IsOp(")"))
            {
                throw this.Unexpected();
            }

            this._p++;
            var body = this.ParseScript(";;", ";&", ";;&", "esac");
            var terminator = this.Cur is { Kind: TokenKind.Op, Op: ";;" or ";&" or ";;&" } t ? t.Op : ";;";
            if (this.Cur is { Kind: TokenKind.Op, Op: ";;" or ";&" or ";;&" })
            {
                this._p++;
            }

            this.SkipNewlines();
            clauses.Add((patterns, body, terminator));
        }
        this._p++; // The esac.
        return new CaseCommand(subject, clauses);
    }

    private FunctionDef ParseFunction(bool keyword)
    {
        if (keyword)
        {
            this._p++;
        }

        var name = this.Cur is { Kind: TokenKind.Word } w && w.Word!.UnquotedLiteral is { } n ? n : throw this.Unexpected();
        this._p++;
        if (this.IsOp("("))
        {
            this._p++;
            if (!this.IsOp(")"))
            {
                throw this.Unexpected();
            }

            this._p++;
        }
        this.SkipNewlines();
        if (this.Cur == null)
        {
            throw new ParseException(CommandSpec.Diagnostics.UnexpectedEof);
        }

        int start = this.Cur.Start;
        var body = this.ParseCommand();
        return new FunctionDef(name, body) { Source = this._src[start..Math.Max(start, this._t[this._p - 1].End)].TrimEnd() };
    }

    private CondCommand ParseCond()
    {
        this._p++; // The [[.
        var items = new List<Word>();
        while (!this.IsWord("]]"))
        {
            switch (this.Cur)
            {
                case null: throw new ParseException(CommandSpec.Diagnostics.EofDoubleBracket);
                case { Kind: TokenKind.Word } w: items.Add(w.Word!); break;
                case { Kind: TokenKind.Op, Op: "&&" or "||" or "(" or ")" } o: items.Add(Word.Lit(o.Op)); break;
                case { Kind: TokenKind.Redirect, Redirect: { Op: "<" or ">", Here: null } r }: items.Add(Word.Lit(r.Op)); break;
                default: throw this.Unexpected();
            }
            this._p++;
        }
        this._p++; // The ]].
        return new CondCommand(items);
    }

    public static bool IsCondBinary(Word w) => w.UnquotedLiteral is { } s && s_condBinary.Contains(s);

    private List<Redirect> ParseRedirects(List<Redirect> into)
    {
        while (this.Cur is { Kind: TokenKind.Redirect } t)
        {
            this._p++;
            var r = t.Redirect!;
            if (r.Here == null)
            {
                if (this.Cur is not { Kind: TokenKind.Word })
                {
                    throw this.Unexpected();
                }

                r = r with { Target = this.Cur.Word };
                this._p++;
            }
            into.Add(r);
        }
        return into;
    }

    internal static bool IsName(string s) => s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') && s.All(c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>
    /// Splits the <c>sub]=value</c> that follows an opening bracket.
    /// </summary>
    /// <remarks>
    /// The subscript may span several parts (<c>arr[$i]=x</c>, <c>m["a b"]=x</c>), so this looks for the first unquoted
    /// <c>]=</c> or <c>]+=</c>.
    /// </remarks>
    internal static (Word Index, Word Value, bool Append)? SplitSubscript(Word w, int offset)
    {
        var index = new List<WordPart>();
        for (int i = 0; i < w.Parts.Count; i++)
        {
            if (w.Parts[i] is not LiteralPart { Quoted: false } l) { index.Add(w.Parts[i]); continue; }
            var text = i == 0 ? l.Text[offset..] : l.Text;
            int plain = text.IndexOf("]=", StringComparison.Ordinal), plus = text.IndexOf("]+=", StringComparison.Ordinal);
            bool append = plus >= 0 && (plain < 0 || plus < plain);
            int at = append ? plus : plain;
            if (at < 0) { if (text.Length > 0) { index.Add(new LiteralPart(text, false)); } continue; }
            if (at > 0)
            {
                index.Add(new LiteralPart(text[..at], false));
            }

            var value = new List<WordPart>();
            var tail = text[(at + (append ? 3 : 2))..];
            if (tail.Length > 0)
            {
                value.Add(new LiteralPart(tail, false));
            }

            value.AddRange(w.Parts.Skip(i + 1));
            return (new Word(index), new Word(value), append);
        }
        return null;
    }

    internal static Assignment? TryAssignment(Word w)
    {
        if (w.Parts is not [LiteralPart { Quoted: false } first, ..])
        {
            return null;
        }

        int eq = first.Text.IndexOf('=');
        int open = first.Text.IndexOf('[');
        if (open > 0 && (eq < 0 || open < eq) && IsName(first.Text[..open]))
        {
            return SplitSubscript(w, open + 1) is var (index, element, plus) ? new Assignment(first.Text[..open], element) { Index = index, Append = plus } : null;
        }

        if (eq <= 0)
        {
            return null;
        }

        var name = first.Text[..eq];
        bool append = name.EndsWith('+');
        if (append)
        {
            name = name[..^1];
        }

        if (!IsName(name))
        {
            return null;
        }

        if (w.Parts is [_, ArrayLiteralPart literal] && eq == first.Text.Length - 1)
        {
            return new Assignment(name, new Word([])) { Elements = literal.Source, Append = append };
        }

        var rest = new List<WordPart>();
        if (eq + 1 < first.Text.Length)
        {
            rest.Add(new LiteralPart(first.Text[(eq + 1)..], false));
        }

        rest.AddRange(w.Parts.Skip(1));
        return new Assignment(name, new Word(rest)) { Append = append };
    }
}

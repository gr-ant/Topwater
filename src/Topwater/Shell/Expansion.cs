// Copyright (c) Grant Miller. Licensed under the MIT License.

// Shell: word expansion, parameters, arithmetic, substitution and field splitting. See docs/architecture.md for the layout.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Parsing;

namespace Topwater;

public sealed partial class Shell
{
    // ---------- parts and arithmetic ----------

    internal async Task<string> ExpandPartAsync(WordPart part, Io io, CancellationToken ct) => part switch
    {
        LiteralPart l => l.Text,
        ExpandedTextPart e => e.Text,
        VariablePart v => await this.ExpandParameterAsync(v.Name, io, ct, v.Quoted).ConfigureAwait(false),
        CommandSubPart c => await this.CaptureAsync(c.Source, io, ct).ConfigureAwait(false),
        ArithPart a => (await this.ArithExpansionAsync(a.Expr, io, ct).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture),
        ProcSubPart p => await this.ProcessSubstitutionAsync(p.Source, io, ct).ConfigureAwait(false),
        _ => "",
    };

    /// <summary>
    /// Expands <c>$(cmd)</c>, <c>`cmd`</c> and <c>${...}</c> inside an arithmetic expression, then evaluates it.
    /// </summary>
    private async Task<long> EvalArithAsync(string expr, Io io, CancellationToken ct)
    {
        // Each level of $(( $(( ... )) )) rereads what is inside it, so unbounded nesting would be quadratic work.
        if (++this._state.ArithDepth > 100) { this._state.ArithDepth = 0; throw new LimitExceeded("arithmetic is nested too deeply", "nesting"); }
        try { return Arith.Eval(this, expr.IndexOfAny(['$', '`']) < 0 ? expr : await this.ExpandSingleAsync(new Word(new Lexer(expr).LexQuoted(null)), io, ct).ConfigureAwait(false)); }
        finally
        {
            if (this._state.ArithDepth > 0)
            {
                this._state.ArithDepth--;
            }
        }
    }
    /// <summary>
    /// Evaluates <c>$(( ))</c>. Unlike <c>(( ))</c> and <c>let</c>, an error here ends the script, as in bash.
    /// </summary>
    private async Task<long> ArithExpansionAsync(string expr, Io io, CancellationToken ct)
    {
        try { return await this.EvalArithAsync(expr, io, ct).ConfigureAwait(false); }
        catch (ShellException e) { throw this.Fatal(io, e.Message, 1); }
    }

    // ---------- parameters ----------

    /// <summary>
    /// Signals a bad substitution such as <c>${x@}</c>. The text bash names in the message is the whole word, or the whole
    /// double-quoted string the expansion is in.
    /// </summary>
    /// <param name="text">The text the message names.</param>
    /// <param name="ends">
    /// Whether the script ends (status 127), as for a bad <c>@</c> operator on a set variable; any other bad substitution
    /// drops the rest of the line.
    /// </param>
    internal sealed class BadSubstitution(string text, bool ends = false) : FatalError(CommandSpec.Format(CommandSpec.Diagnostics.BadSubstitution, ("text", text)), 127)
    {
        public bool Ends { get; } = ends;
    }

    /// <summary>
    /// Reports a bad substitution and unwinds as bash does: either the script ends or the rest of the line is dropped.
    /// </summary>
    private Exception BadSubstitutionStop(Io io, string message, bool ends)
    {
        if (ends)
        {
            return this.Fatal(io, message, 127);
        }

        io.Err.WriteLine($"{this.ErrPrefix}{message}");
        this.LastExitCode = 1;
        return new LineAbort();
    }

    /// <summary>
    /// Expands <c>parts[i]</c>. A bad substitution there ends the script, naming the word or quoted string around it.
    /// </summary>
    private async Task<string> ExpandPartInAsync(IReadOnlyList<WordPart> parts, int i, Io io, CancellationToken ct)
    {
        try { return await this.ExpandPartAsync(parts[i], io, ct).ConfigureAwait(false); }
        catch (BadSubstitution e)
        {
            static bool InString(WordPart p) => p.Quoted && p is not LiteralPart { Verbatim: true };
            int a = 0, b = parts.Count - 1;
            if (InString(parts[i]))
            {
                for (a = i; a > 0 && InString(parts[a - 1]); a--) { }
                for (b = i; b + 1 < parts.Count && InString(parts[b + 1]); b++) { }
            }
            // shortcut: the text is rebuilt from the parsed parts, so $x reads ${x} and quotes inside an unquoted word are lost.
            // Keep source spans if that ever matters.
            throw this.BadSubstitutionStop(io, CommandSpec.Format(CommandSpec.Diagnostics.BadSubstitution, ("text", new Word(parts.Skip(a).Take(b - a + 1).ToList()).ToString())), e.Ends);
        }
    }

    /// <summary>
    /// Handles an expansion error that ends a non-interactive bash: the shell exits, or a subshell exits with status 1.
    /// </summary>
    private ExitSignal Fatal(Io io, string message, int code)
    {
        io.Err.WriteLine($"{this.ErrPrefix}{message}");
        return new ExitSignal(this._state.Subshell > 0 ? 1 : code);
    }

    private static readonly Regex s_paramRe = new(@"^([A-Za-z_][A-Za-z0-9_]*|[0-9]+|[@*#?$!-])(.*)$", RegexOptions.Singleline);
    private static readonly Regex s_indirectRe = new(@"^!([A-Za-z_][A-Za-z0-9_]*|[0-9]+|[@*#?$!-])(.*)$", RegexOptions.Singleline);
    private static readonly Regex s_prefixRe = new(@"^!([A-Za-z_][A-Za-z0-9_]*)[*@]$");

    /// <summary>
    /// Splits <c>${p-w}</c>, <c>${p:-w}</c>, <c>${p=w}</c>, <c>${p:=w}</c>, <c>${p+w}</c>, <c>${p:+w}</c>, <c>${p?w}</c> and
    /// <c>${p:?w}</c> into the operator and the word. Returns <see langword="null"/> for any other operator.
    /// </summary>
    private static (string Op, string Word)? DefaultOp(string rest)
    {
        int n = rest.Length > 0 && rest[0] == ':' ? 2 : 1;
        return rest.Length >= n && rest[n - 1] is '-' or '=' or '+' or '?' ? (rest[..n], rest[n..]) : null;
    }

    /// <summary>
    /// Resolves <c>${!name...}</c> to the expression with the value of <c>name</c> in its place. Returns
    /// <see langword="null"/> if <paramref name="expr"/> is not an indirection.
    /// </summary>
    private string? IndirectTarget(string expr)
    {
        if (expr.Length < 2 || expr[0] != '!' || s_prefixRe.IsMatch(expr) || ArrayRef(expr) is { Keys: true } || s_indirectRe.Match(expr) is not { Success: true } m)
        {
            return null;
        }

        var name = m.Groups[1].Value;
        if (this.HasAttr(name, 'n'))
        {
            return null; // ${!ref} of a nameref is the name it refers to.
        }

        var target = this.GetVariable(name);
        if (target.Length == 0)
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.InvalidIndirect, ("name", name)));
        }

        return target + m.Groups[2].Value;
    }

    private const int MaxCachedParamWord = 4096;

    /// <summary>
    /// Gets the word of <c>${x op word}</c>, lexed once per distinct text. Quotes in it apply, and inside <c>"..."</c> a
    /// <c>'</c> is literal.
    /// </summary>
    private Word ParamWord(string text, bool quoted)
    {
        if (this._paramWords.TryGetValue((text, quoted), out var w))
        {
            return w;
        }

        if (this._paramWords.Count >= 512)
        {
            this._paramWords.Clear();
        }

        try { w = new Word(new Lexer(text).LexParamWord(quoted)); }
        catch (ParseException e) { throw new ShellException(e.Message); }
        // Only short words: the cache outlives the call, and 512 long ones would hold memory no limit counts.
        return text.Length > MaxCachedParamWord ? w : this._paramWords[(text, quoted)] = w;
    }

    private Task<string> ParamWordAsync(string text, bool quoted, Io io, CancellationToken ct) => this.ExpandSingleAsync(this.ParamWord(text, quoted), io, ct);

    /// <summary>
    /// Turns the replacement of <c>${x/pat/rep}</c> into a .NET replacement string. An unquoted <c>&amp;</c> stands for the
    /// match, as in bash 5.2.
    /// </summary>
    private async Task<string> ReplacementAsync(string text, bool quoted, Io io, CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (var part in this.ParamWord(text, quoted).Parts)
        {
            var t = await this.ExpandPartAsync(part, io, ct).ConfigureAwait(false);
            if (sb.Length == 0 && part is LiteralPart { Quoted: false } && this.TildePrefix(t) is var (home, length))
            {
                t = home + t[length..];
            }

            t = t.Replace("$", "$$");
            sb.Append(part.Quoted ? t : t.Replace("&", "$0"));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Expands a parameter expression: <c>${name}</c>, <c>${#name}</c>, <c>${name:-x}</c>, <c>${name%pat}</c>,
    /// <c>${name/a/b}</c>, <c>${name:1:2}</c>, <c>${name^^}</c>, <c>${name@Q}</c>, <c>${!name}</c> and the rest.
    /// </summary>
    private async Task<string> ExpandParameterAsync(string expr, Io io, CancellationToken ct, bool quoted = false)
    {
        // Each level of ${x:-${x#${x/a/...}}} relexes and holds what is inside it, so unbounded nesting would be quadratic
        // work, and even 100 levels of a 1 MB word would hold hundreds of megabytes: both the levels and the characters
        // they hold together are capped.
        this._state.ParamChars = this._state.ParamDepth == 0 ? expr.Length : this._state.ParamChars + expr.Length;
        if (++this._state.ParamDepth > 100 || this._state.ParamChars > this.Options.MaxStringBytes)
        {
            this._state.ParamDepth = 0;
            throw new LimitExceeded(CommandSpec.Diagnostics.ParameterNested, "nesting");
        }

        try { return await this.ExpandParameterCoreAsync(expr, io, ct, quoted).ConfigureAwait(false); }
        finally
        {
            if (this._state.ParamDepth > 0)
            {
                this._state.ParamDepth--;
            }
        }
    }

    private async Task<string> ExpandParameterCoreAsync(string expr, Io io, CancellationToken ct, bool quoted)
    {
        if (expr.Length > 1 && expr[0] == '!')
        {
            if (s_prefixRe.Match(expr) is { Success: true } pm)
            {
                return string.Join(' ', this.Environment.Keys.Concat(this.Arrays.Keys).Where(k => k.StartsWith(pm.Groups[1].Value, StringComparison.Ordinal) && k != ScratchVariable)
                    .Distinct().Order(StringComparer.Ordinal));
            }

            if (Parser.IsName(expr[1..]) && this.HasAttr(expr[1..], 'n'))
            {
                return this.Environment.GetValueOrDefault(expr[1..], "");
            }

            if (this.IndirectTarget(expr) is { } target)
            {
                return await this.ExpandParameterAsync(target, io, ct, quoted).ConfigureAwait(false);
            }
        }
        if (expr.Length > 1 && expr[0] == '#' && ArrayRef(expr[1..]) is { Keys: false, Tail: "" } counted)
        {
            if (counted.Sub is "@" or "*")
            {
                return (this.GetArray(counted.Name) is { } a ? a.Items.Count : this.LookUp(counted.Name) != null ? 1 : 0).ToString(CultureInfo.InvariantCulture);
            }

            return (this.GetElement(counted.Name, await this.SubscriptAsync(counted.Sub, io, ct).ConfigureAwait(false)) ?? "").Length.ToString(CultureInfo.InvariantCulture);
        }
        // As one string, ${a[*]} joins with the first character of IFS and ${a[@]} joins with a space.
        if (await this.ArrayElementsAsync(expr, io, ct, quoted).ConfigureAwait(false) is { } all)
        {
            return string.Join(ArrayRef(expr)!.Value.Sub == "*" ? this.IfsJoiner : " ", all);
        }

        if (ArrayRef(expr) is { Keys: false } one)
        {
            string? element;
            try { element = this.GetElement(one.Name, await this.SubscriptAsync(one.Sub, io, ct).ConfigureAwait(false)); }
            catch (ShellException e) when (e is not FatalError) { io.Err.WriteLine($"{this.ErrPrefix}{e.Message}"); element = null; } // As in bash, the error is reported and the expansion is empty.
            return await this.ElementOpAsync(element, one.Tail, io, ct, quoted).ConfigureAwait(false);
        }
        if (expr.Length > 1 && expr[0] == '#')
        {
            if (expr[1..] is "@" or "*")
            {
                return this.Positional.Count.ToString(CultureInfo.InvariantCulture);
            }

            this.CheckSet(expr[1..], io);
            return this.GetVariable(expr[1..]).Length.ToString(CultureInfo.InvariantCulture);
        }
        var m = s_paramRe.Match(expr);
        if (!m.Success)
        {
            throw new BadSubstitution("${" + expr + "}");
        }

        var name = m.Groups[1].Value;
        var rest = m.Groups[2].Value;
        var value = this.GetVariable(name);
        var defaultOp = DefaultOp(rest);
        if (defaultOp == null)
        {
            this.CheckSet(name, io); // The defaults handle unset variables.
        }

        if (rest.Length == 0)
        {
            return value;
        }

        if (defaultOp is var (op, word))
        {
            bool missing = op[0] == ':' ? value.Length == 0 : !this.IsSet(name);
            switch (op[^1])
            {
                case '-': return missing ? await this.ParamWordAsync(word, quoted, io, ct).ConfigureAwait(false) : value;
                case '=':
                    if (!missing)
                    {
                        return value;
                    }

                    if (!Parser.IsName(name))
                    {
                        throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.CannotAssign, ("name", name)));
                    }

                    this.SetVar(name, await this.ParamWordAsync(word, quoted, io, ct).ConfigureAwait(false));
                    return this.GetVariable(name);
                case '+': return missing ? "" : await this.ParamWordAsync(word, quoted, io, ct).ConfigureAwait(false);
                default:
                    if (missing)
                    {
                        throw this.Fatal(io, $"{name}: {(word.Length > 0 ? await this.ParamWordAsync(word, quoted, io, ct).ConfigureAwait(false) : op[0] == ':' ? "parameter null or not set" : "parameter not set")}", 127);
                    }

                    return value;
            }
        }
        if (rest[0] is '#' or '%')
        {
            bool longest = rest.Length > 1 && rest[1] == rest[0];
            var re = Glob.ToRegex(await this.PatternAsync(this.ParamWord(rest[(longest ? 2 : 1)..], quoted), io, ct).ConfigureAwait(false), slashes: true);
            if (rest[0] == '#')
            {
                for (int i = longest ? value.Length : 0; longest ? i >= 0 : i <= value.Length; i += longest ? -1 : 1)
                {
                    if (re.IsMatch(value[..i]))
                    {
                        return value[i..];
                    }
                }
            }
            else
            {
                for (int i = longest ? 0 : value.Length; longest ? i <= value.Length : i >= 0; i += longest ? 1 : -1)
                {
                    if (re.IsMatch(value[i..]))
                    {
                        return value[..i];
                    }
                }
            }
            return value;
        }
        if (rest[0] == '/')
        {
            var body = rest[1..];
            char mode = body.Length > 0 && body[0] is '/' or '#' or '%' ? body[0] : ' ';
            if (mode != ' ')
            {
                body = body[1..];
            }
            // The pattern ends at the first unquoted '/'. After `//`, a leading '/' is part of the pattern.
            int slash = -1;
            for (int i = mode == '/' && body.StartsWith('/') ? 1 : 0; i < body.Length; i++)
            {
                if (body[i] == '\\') { i++; continue; }
                if (body[i] == '\'' && !quoted) { i = body.IndexOf('\'', i + 1) is var q and >= 0 ? q : body.Length; continue; }
                if (body[i] == '"') { for (i++; i < body.Length && body[i] != '"'; i++) { if (body[i] == '\\') { i++; } } continue; }
                if (body[i] == '/') { slash = i; break; }
            }
            var pat = Glob.ToRegexBody(await this.PatternAsync(this.ParamWord(slash < 0 ? body : body[..slash], quoted), io, ct).ConfigureAwait(false), slashes: true);
            var rep = slash < 0 ? "" : await this.ReplacementAsync(body[(slash + 1)..], quoted, io, ct).ConfigureAwait(false);
            // An empty pattern matches nothing, except at an anchor: ${x/#/pre-} and ${x/%/-post} add to the ends.
            if (pat.Length == 0)
            {
                return mode == '#' ? rep.Replace("$$", "$") + value : mode == '%' ? value + rep.Replace("$$", "$") : value;
            }

            var re = Glob.Cached(mode == '#' ? "^(?:" + pat + ")" : mode == '%' ? "(?:" + pat + ")$" : pat, RegexOptions.Singleline);
            // ${x//?/$x} grows with the square of x, so refuse it before building it.
            if (mode == '/' && value.Length + (long)rep.Length * (value.Length + 1) > this.Options.MaxStringBytes
                && value.Length + (long)rep.Length * re.Count(value) > this.Options.MaxStringBytes)
            {
                throw this.TooLarge("expansion", "write the data to a file instead");
            }

            return re.Replace(value, rep, mode == '/' ? -1 : 1);
        }
        if (rest[0] is '^' or ',' or '~')
        {
            // Case changes: ${x^}, ${x^^}, ${x,}, ${x,,}, ${x~} and ${x~~}, optionally only for characters matching a
            // pattern, as in ${x^^[aeiou]}.
            bool every = rest.Length > 1 && rest[1] == rest[0];
            var only = rest.Length > (every ? 2 : 1) ? Glob.ToRegex(await this.PatternAsync(this.ParamWord(rest[(every ? 2 : 1)..], quoted), io, ct).ConfigureAwait(false), slashes: true) : null;
            var chars = value.ToCharArray();
            for (int i = 0; i < chars.Length && (every || i == 0); i++)
            {
                if (only == null || only.IsMatch(chars[i].ToString()))
                {
                    chars[i] = rest[0] == '^' || rest[0] == '~' && char.IsLower(chars[i]) ? char.ToUpperInvariant(chars[i]) : char.ToLowerInvariant(chars[i]);
                }
            }

            return new string(chars);
        }
        if (rest.Length == 2 && rest[0] == '@')
        {
            if (rest[1] == 'a')
            {
                return Builtins.AttributeFlags(this, this.Resolve(name));
            }

            if (!this.IsSet(name))
            {
                return "";
            }

            return rest[1] switch
            {
                'Q' or 'K' => QuoteValue(value),
                'E' => Builtins.Unescape(value, keepUnknown: true),
                'U' => value.ToUpperInvariant(),
                'L' => value.ToLowerInvariant(),
                'u' => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..],
                'A' => Builtins.AttributeFlags(this, this.Resolve(name)) is { Length: > 0 } flags ? $"declare -{flags} {name}={QuoteValue(value)}" : $"{name}={QuoteValue(value)}",
                'P' => value,
                _ => throw new BadSubstitution("${" + expr + "}", ends: true),
            };
        }
        if (rest[0] == ':')
        {
            var spec = rest[1..].Split(':', 2);
            long offset = await this.EvalArithAsync(spec[0], io, ct).ConfigureAwait(false);
            if (offset < 0)
            {
                offset += value.Length;
            }

            if (offset < 0 || offset > value.Length)
            {
                return "";
            }

            var tail = value[(int)offset..];
            if (spec.Length == 1)
            {
                return tail;
            }

            long len = await this.EvalArithAsync(spec[1], io, ct).ConfigureAwait(false);
            if (len < 0 && (len += tail.Length) < 0)
            {
                throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.SubstringNegative, ("expression", spec[1].Trim())));
            }

            return tail[..(int)Math.Min(len, tail.Length)];
        }
        if (rest == "@" && !this.IsSet(name))
        {
            return ""; // Bash looks at the operator only when there is a value.
        }

        throw new BadSubstitution("${" + expr + "}", ends: rest.StartsWith('@'));
    }

    /// <summary>
    /// Applies <c>set -u</c>: expanding an unset variable is an error that ends the shell or subshell, as in bash.
    /// </summary>
    private void CheckSet(string name, Io io)
    {
        if (!this.Nounset || name is "@" or "*" || this.IsSet(name))
        {
            return;
        }

        throw this.Fatal(io, CommandSpec.Format(CommandSpec.Diagnostics.UnboundVariable, ("name", name)), 127);
    }

    // ---------- substitution ----------

    /// <summary>
    /// Runs <c>$(...)</c> and <c>&lt;(...)</c> in a subshell that, as in bash, does not inherit <c>set -e</c> unless
    /// <c>shopt inherit_errexit</c> is on.
    /// </summary>
    private async Task<int> RunSubstitutionAsync(string source, Io io, CancellationToken ct)
    {
        var errexit = this.Errexit;
        if (!this.Shopts.Contains("inherit_errexit"))
        {
            this.Errexit = false;
        }

        try { return await this.RunScriptTextAsync(source, io, subshell: true, ct, substitution: true).ConfigureAwait(false); }
        finally { this.Errexit = errexit; }
    }

    /// <summary>
    /// Runs <c>&lt;(cmd)</c>: writes the output of <c>cmd</c> to <c>/dev/fd/N</c>, which is removed after the tool call, and
    /// returns that path.
    /// </summary>
    private async Task<string> ProcessSubstitutionAsync(string source, Io io, CancellationToken ct)
    {
        var output = new CappedWriter(this);
        await this.RunSubstitutionAsync(source, io with { Stdin = new StdinBuffer(""), Out = output }, ct).ConfigureAwait(false);
        var path = $"/dev/fd/{63 + this._procSubCount++}";
        using (this.Fs.AsRoot())
        using (this.Labels?.As(output.Label))
        {
            this.Fs.WriteAllText(path, output.ToString());
        }

        return path;
    }

    private async Task<string> CaptureAsync(string source, Io io, CancellationToken ct)
    {
        if (ReadFileWord(source) is { } fileWord) // $(< file) is the file's contents.
        {
            var target = await this.ExpandSingleAsync(fileWord, io, ct).ConfigureAwait(false);
            try
            {
                var text = this.Labels is { } labels ? labels.ToFloor(() => this.Fs.ReadAllText(this.ResolvePath(target))) : this.Fs.ReadAllText(this.ResolvePath(target));
                this.LastExitCode = 0;
                return text.TrimEnd('\n');
            }
            catch (ShellException e)
            {
                io.Err.WriteLine($"{this.ErrPrefix}{target}: {e.Message[(e.Message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..]}");
                this.LastExitCode = 1;
                return "";
            }
        }
        var output = new CappedWriter(this);
        this.LastExitCode = await this.RunSubstitutionAsync(source, io with { Stdin = new StdinBuffer(""), Out = output }, ct).ConfigureAwait(false);
        this.Labels?.RaiseFloor(output.Label.Join(this.Labels.Status)); // The output and the status become shell state.
        return output.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// Gets the file word of <c>$(&lt; file)</c>, or <see langword="null"/> when the substitution is anything else.
    /// </summary>
    private static Word? ReadFileWord(string source)
    {
        if (!source.Contains('<'))
        {
            return null;
        }

        Script script;
        try { script = Parser.Parse(source); }
        catch (ParseException) { return null; }
        return script.Items is [{ Rest.Count: 0, First: { Negate: false, Commands: [SimpleCommand { Words.Count: 0, Assignments.Count: 0 } cmd] } }]
               && cmd.Redirects is [{ Op: "<" } r] ? r.Target : null;
    }

    // ---------- words ----------

    /// <summary>
    /// Expands a word without field splitting or globbing, as for redirection targets, here-documents and case subjects.
    /// </summary>
    internal async Task<string> ExpandSingleAsync(Word word, Io io, CancellationToken ct)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < word.Parts.Count; i++)
        {
            var text = await this.ExpandPartInAsync(word.Parts, i, io, ct).ConfigureAwait(false);
            if (i == 0 && word.Parts[i] is LiteralPart { Quoted: false } && this.TildePrefix(text) is var (home, length))
            {
                text = home + text[length..];
            }

            if (sb.Length + (long)text.Length > this.Options.MaxStringBytes)
            {
                throw this.TooLarge("expansion", "write the data to a file instead");
            }

            sb.Append(text);
        }
        return sb.ToString();
    }

    private static readonly Regex s_assignmentTilde = new(@"(?<=^|:)~([A-Za-z0-9_.-]*)(?=/|:|$)");

    /// <summary>
    /// Expands an assignment's value into one string, with <c>~</c> expanded at the start and after each <c>:</c>, as in
    /// <c>PATH=~/bin:~/x</c>.
    /// </summary>
    internal async Task<string> ExpandAssignmentAsync(Word word, Io io, CancellationToken ct)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < word.Parts.Count; i++)
        {
            var text = await this.ExpandPartInAsync(word.Parts, i, io, ct).ConfigureAwait(false);
            if (word.Parts[i] is LiteralPart { Quoted: false } && text.Contains('~'))
            {
                bool atStart = i == 0 || sb.Length > 0 && sb[^1] == ':';
                text = s_assignmentTilde.Replace(text, m => (m.Index == 0 && !atStart ? null : this.TildeValue(m.Groups[1].Value)) ?? m.Value);
            }
            sb.Append(text);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Expands a word into a glob pattern: quoted text is escaped, and unquoted text keeps its wildcards.
    /// </summary>
    internal async Task<string> PatternAsync(Word word, Io io, CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (var part in word.Parts)
        {
            var text = await this.ExpandPartAsync(part, io, ct).ConfigureAwait(false);
            sb.Append(part.Quoted ? Glob.Escape(text) : text);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Gets the directory that <c>~</c>, <c>~user</c>, <c>~+</c> or <c>~-</c> names, or <see langword="null"/> for an
    /// unknown user.
    /// </summary>
    private string? TildeValue(string user) => user switch
    {
        "" => this.Environment.GetValueOrDefault("HOME", "/"),
        "+" => this._state.Vars.Cwd,
        "-" => this.Environment.GetValueOrDefault("OLDPWD"),
        "root" => "/root",
        _ when user == this.Options.User => "/home/" + user,
        _ => null,
    };

    /// <summary>
    /// Reads a leading <c>~</c> or <c>~user</c>, up to the first <c>/</c>, and returns its directory and how many characters it
    /// spans.
    /// </summary>
    private (string Home, int Length)? TildePrefix(string text)
    {
        if (text.Length == 0 || text[0] != '~')
        {
            return null;
        }

        int end = text.IndexOf('/');
        if (end < 0)
        {
            end = text.Length;
        }

        return this.TildeValue(text[1..end]) is { } home ? (home, end) : null;
    }

    /// <summary>
    /// Splits text on IFS as bash does: runs of IFS whitespace collapse and are trimmed at the ends, and every other IFS
    /// character delimits one field.
    /// </summary>
    /// <param name="text">The text to split.</param>
    /// <param name="ifs">The field separators.</param>
    /// <param name="maxFields">
    /// When greater than 0, the most fields to make; the rest of the line goes into the last field, as for <c>read a b</c>.
    /// </param>
    /// <returns>The fields.</returns>
    internal static List<string> SplitFields(string text, string ifs, int maxFields = 0)
    {
        if (ifs.Length == 0)
        {
            return text.Length > 0 ? [text] : [];
        }

        var ws = string.Concat(" \t\n".Where(ifs.Contains));
        var other = string.Concat(ifs.Where(c => !ws.Contains(c)));
        if (ws.Length > 0)
        {
            text = text.Trim(ws.ToCharArray());
        }

        if (text.Length == 0)
        {
            return [];
        }

        static string Set(string chars) => "[" + string.Concat(chars.Select(c => c is '\\' or ']' or '[' or '^' or '-' ? "\\" + c : c.ToString())) + "]";
        string wsRx = Set(ws), otherRx = Set(other);
        var sep = other.Length == 0 ? wsRx + "+" : ws.Length == 0 ? otherRx : $"{wsRx}*{otherRx}{wsRx}*|{wsRx}+";
        var fields = Glob.Cached(sep, RegexOptions.None).Split(text, Math.Max(0, maxFields)).ToList();
        if (maxFields <= 0 && other.Length > 0 && fields.Count > 0 && fields[^1].Length == 0)
        {
            fields.RemoveAt(fields.Count - 1); // "a,b," is two fields.
        }

        return fields;
    }

    private sealed class Field
    {
        public readonly StringBuilder Text = new();
        public readonly StringBuilder Pattern = new();
        public bool HasGlob, HasContent;
    }

    /// <summary>
    /// Gets the word's parts for an unquoted <c>${p:-word}</c> or <c>${p:+word}</c> whose word applies, so quotes inside the
    /// word still keep it from being split (<c>${v:-"a b"}</c> is one field). Returns <see langword="null"/> when the value of
    /// <c>p</c> itself applies.
    /// </summary>
    private async Task<IReadOnlyList<WordPart>?> AlternativeWordAsync(string expr, Io io, CancellationToken ct)
    {
        var element = ArrayRef(expr);
        var match = element == null ? s_paramRe.Match(expr) : null;
        var rest = element is { Keys: false } r && r.Sub is not ("@" or "*") ? r.Tail : match is { Success: true } ? match.Groups[2].Value : "";
        if (DefaultOp(rest) is not var (op, word) || op[^1] is not ('-' or '+'))
        {
            return null;
        }

        var value = element != null ? this.GetElement(element.Value.Name, await this.SubscriptAsync(element.Value.Sub, io, ct).ConfigureAwait(false))
            : this.IsSet(match!.Groups[1].Value) ? this.GetVariable(match.Groups[1].Value) : null;
        bool missing = op[0] == ':' ? string.IsNullOrEmpty(value) : value == null;
        if (op[^1] == '-' ? !missing : missing)
        {
            return op[^1] == '-' ? null : [];
        }
        // The word's unquoted text is split like that of any expansion.
        return this.ParamWord(word, false).Parts.Select(p => p is LiteralPart { Quoted: false } l ? new ExpandedTextPart(l.Text) : p).ToList();
    }

    internal async Task<List<string>> ExpandWordsAsync(IEnumerable<Word> words, Io io, CancellationToken ct)
    {
        var result = new List<string>();
        long total = 0; // Counts all the words together, so {1..10000}$big can't multiply a big value.
        long relexed = 0; // Each level of ${x:-${x:-...}} is lexed again, so deep nesting would be quadratic.
        foreach (var word in words.SelectMany(Brace.Expand))
        {
            var fields = new List<Field>();
            var cur = new Field();
            void End() { if (cur.HasContent) { fields.Add(cur); } cur = new Field(); }
            void AddText(string s, bool quoted)
            {
                if ((total += s.Length) > this.Options.MaxStringBytes)
                {
                    throw this.TooLarge("expansion", "write the data to a file instead");
                }

                cur.Text.Append(s);
                cur.Pattern.Append(quoted ? Glob.Escape(s) : s);
                if (!quoted && Glob.HasWildcard(s))
                {
                    cur.HasGlob = true;
                }

                cur.HasContent = true;
            }
            // An unquoted $VAR, $(cmd) or $((...)) is split into fields on $IFS.
            void AddSplit(string text)
            {
                var ifs = this.Ifs;
                var pieces = SplitFields(text, ifs);
                if (pieces.Count == 0) { if (text.Length > 0 && ifs.Length > 0) { End(); } return; }
                if (ifs.Contains(text[0]))
                {
                    End();
                }

                for (int k = 0; k < pieces.Count; k++)
                {
                    if (k > 0)
                    {
                        End();
                    }

                    AddText(pieces[k], false);
                }
                if (ifs.Contains(text[^1]))
                {
                    End();
                }
            }
            // "$@" and "${a[@]}" give one field per item, and none at all when there are no items. Unquoted, each item is
            // split as well.
            void AddEach(IReadOnlyList<string> items, bool quoted)
            {
                for (int k = 0; k < items.Count; k++)
                {
                    if (k > 0)
                    {
                        End();
                    }

                    if (quoted)
                    {
                        AddText(items[k], true);
                    }
                    else
                    {
                        AddSplit(items[k]);
                    }
                }
            }

            IReadOnlyList<WordPart> parts = word.Parts;
            for (int i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                if (part is VariablePart vp)
                {
                    var name = this.IndirectTarget(vp.Name) ?? vp.Name;
                    if (name == "@" || name == "*" && !vp.Quoted) { AddEach(this.Positional, vp.Quoted); continue; }
                    if (name is ['@' or '*', ':', .. var slice] && DefaultOp(name[1..]) == null)
                    {
                        // ${@:2} and ${@:2:3} slice the parameters, not the characters, and ${@:0} starts at $0.
                        var spec = slice.Split(':', 2);
                        List<string> all = ["bash", .. this.Positional];
                        long from = await this.EvalArithAsync(spec[0], io, ct).ConfigureAwait(false);
                        if (from < 0)
                        {
                            from += all.Count;
                        }

                        long count = spec.Length == 1 ? all.Count : await this.EvalArithAsync(spec[1], io, ct).ConfigureAwait(false);
                        var items = from < 0 || from > all.Count ? [] : all.Skip((int)from).Take((int)Math.Clamp(count, 0, all.Count)).ToList();
                        if (vp.Quoted && name[0] == '*')
                        {
                            AddText(string.Join(this.IfsJoiner, items), true);
                        }
                        else
                        {
                            AddEach(items, vp.Quoted);
                        }

                        continue;
                    }
                    if (ArrayRef(name) is { Sub: "@" or "*" } ar && (ar.Sub == "@" || !vp.Quoted) && await this.ArrayElementsAsync(name, io, ct, vp.Quoted).ConfigureAwait(false) is { } elements)
                    {
                        AddEach(elements, vp.Quoted);
                        continue;
                    }
                    if (!vp.Quoted && name.AsSpan().IndexOfAny('-', '+') >= 0 && await this.AlternativeWordAsync(name, io, ct).ConfigureAwait(false) is { } alternative)
                    {
                        if ((relexed += name.Length) > this.Options.MaxStringBytes)
                        {
                            throw new LimitExceeded(CommandSpec.Diagnostics.ParameterNested, "nesting");
                        }

                        parts = [.. parts.Take(i), .. alternative, .. parts.Skip(i + 1)];
                        i--;
                        continue;
                    }
                    if (name != vp.Name)
                    {
                        part = vp with { Name = name };
                    }
                }
                var text = part == parts[i] ? await this.ExpandPartInAsync(parts, i, io, ct).ConfigureAwait(false) : await this.ExpandPartAsync(part, io, ct).ConfigureAwait(false);
                if (part is LiteralPart)
                {
                    if (i == 0 && !part.Quoted && this.TildePrefix(text) is var (home, length))
                    {
                        AddText(home, true); // The home path is never globbed.
                        text = text[length..];
                        if (text.Length == 0)
                        {
                            continue;
                        }
                    }
                    AddText(text, part.Quoted);
                    continue;
                }
                if (part.Quoted)
                {
                    AddText(text, true);
                }
                else
                {
                    AddSplit(text);
                }
            }
            End();

            foreach (var f in fields)
            {
                // The names a glob finds become words, which can reach variables, so a listing raises the floor.
                var matches = !f.HasGlob || this.Noglob ? [] : this.Labels is { } labels ? labels.ToFloor(() => Glob.Expand(this, f.Pattern.ToString())) : Glob.Expand(this, f.Pattern.ToString());
                if (matches.Count > 0)
                {
                    result.AddRange(matches);
                }
                else if (!(f.HasGlob && !this.Noglob && this.Shopts.Contains("nullglob")))
                {
                    result.Add(f.Text.ToString());
                }
            }
        }
        return result;
    }
}

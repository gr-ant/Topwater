// Copyright (c) Grant Miller. Licensed under the MIT License.

// sed, the stream editor. The command is registered with the text commands. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Topwater;

internal static class Sed
{
    private abstract record Addr;
    private sealed record LineAddr(int Line) : Addr;
    private sealed record LastAddr : Addr;
    private sealed record RegexAddr(Regex Re) : Addr;
    private sealed record StepAddr(int First, int Step) : Addr;
    private sealed record ZeroAddr : Addr;          // 0,/re/: the range may end on the first line.
    private sealed record PlusAddr(int Count) : Addr; // addr,+N.
    private sealed record MultAddr(int Count) : Addr; // addr,~N.

    private abstract record ReplPart;
    private sealed record LitPart(string Text) : ReplPart;
    private sealed record GroupPart(int Group) : ReplPart;
    private sealed record CasePart(char Op) : ReplPart;

    private sealed class Cmd
    {
        public Addr? A1, A2;
        public bool Negate, InRange;
        public int RangeEnd;
        public char Op;
        public Regex? Re;
        public List<ReplPart> Repl = [];
        public bool Global, Print;
        public int Nth = 1;
        public string Text = "", Label = "";
        public int Target; // The jump target for b, t and T, and for skipping a { block.
        public int Code;
        public Dictionary<char, char> Table = [];
    }

    // The help text (spec/commands/sed.json) is also printed after a usage error.
    private static string Usage => CommandSpec.Of("sed").Help!;

    public static async Task<int> RunAsync(CommandContext ctx)
    {
        // For a bad command line, print the complaint and then the whole usage text on stderr.
        int Bad(string message) { ctx.Stderr.Write((message.Length > 0 ? $"sed: {message}\n" : "") + Usage); return 1; }
        var scripts = new List<(string Text, string Where)>();
        int expressions = 0;
        void AddScript(char kind, string value)
        {
            if (kind == 'e') { scripts.Add((value, $"-e expression #{++expressions}")); return; }
            string text;
            // A directory reads as an empty script, as in GNU sed.
            try { text = value == "-" ? ctx.StdinText : ctx.Fs.IsDirectory(ctx.ResolvePath(value)) ? "" : ctx.Fs.ReadAllText(ctx.ResolvePath(value)); }
            catch (ShellException e) { throw new ShellException(CommandSpec.Message("sed", "cannotOpenScript", ("file", value), ("errno", e.Message[(e.Message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..])), 4); }
            scripts.Add((text, $"file {value}"));
        }
        var files = new List<string>();
        bool quiet = false, extended = false, separate = false, inPlace = false;
        var suffix = "";
        var args = ctx.Args;
        for (int i = 0; i < args.Count;)
        {
            var arg = args[i++];
            if (arg == "--") { files.AddRange(args.Skip(i)); break; }
            if (arg.StartsWith("--"))
            {
                var name = arg[2..];
                string? value = null;
                if (name.IndexOf('=') is var eq and >= 0) { value = name[(eq + 1)..]; name = name[..eq]; }
                switch (name)
                {
                    case "quiet" or "silent": quiet = true; break;
                    case "regexp-extended": extended = true; break;
                    case "separate": separate = true; break;
                    case "in-place": inPlace = true; suffix = value ?? ""; break;
                    case "expression" or "file":
                        if (value == null && i >= args.Count)
                        {
                            return Bad(CommandSpec.Format(CommandSpec.Getopt.MissingLongArgument, ("option", name)));
                        }

                        AddScript(name[0], value ?? args[i++]);
                        break;
                    case "posix" or "debug" or "sandbox" or "follow-symlinks" or "unbuffered": break;
                    case "help": ctx.Stdout.Write(Usage); return 0;
                    default: return Bad(CommandSpec.Format(CommandSpec.Getopt.UnrecognizedOption, ("option", arg)));
                }
                continue;
            }
            if (arg.Length < 2 || arg[0] != '-') { files.Add(arg); continue; }
            for (int k = 1; k < arg.Length; k++)
            {
                char f = arg[k];
                if (f == 'n')
                {
                    quiet = true;
                }
                else if (f is 'E' or 'r')
                {
                    extended = true;
                }
                else if (f == 's')
                {
                    separate = true;
                }
                else if (f == 'u') { }
                else if (f == 'i') { inPlace = true; suffix = arg[(k + 1)..]; break; } // As in GNU sed, -i takes the rest of the word as a backup suffix.
                else if (f is 'e' or 'f')
                {
                    var value = arg[(k + 1)..];
                    if (value.Length == 0 && i >= args.Count)
                    {
                        return Bad(CommandSpec.Format(CommandSpec.Getopt.MissingShortArgument, ("option", f.ToString())));
                    }

                    AddScript(f, value.Length > 0 ? value : args[i++]);
                    break;
                }
                else
                {
                    return Bad(CommandSpec.Format(CommandSpec.Getopt.InvalidOption, ("option", f.ToString())));
                }
            }
        }
        if (scripts.Count == 0)
        {
            if (files.Count == 0)
            {
                return Bad("");
            }

            AddScript('e', files[0]);
            files.RemoveAt(0);
        }
        if (scripts[0].Text.StartsWith("#n"))
        {
            quiet = true; // A script that opens with "#n" means -n.
        }

        var cmds = Parse(scripts, extended);
        bool stdinRead = false;
        string? ReadFile(string f)
        {
            if (f == "/dev/stdin") { if (stdinRead) { return ""; } stdinRead = true; return ctx.StdinText; } // Standard input is read only once.
            try { var path = ctx.ResolvePath(f); return ctx.Fs.IsFile(path) ? ctx.Fs.ReadAllText(path) : null; }
            catch (ShellException) { return null; }
        }

        if (inPlace)
        {
            if (files.Count == 0)
            {
                throw new ShellException(CommandSpec.Message("sed", "noInputFiles"), 1);
            }

            int code = 0;
            foreach (var f in files)
            {
                var path = ctx.ResolvePath(f);
                string original;
                try { original = ctx.Fs.ReadAllText(path); }
                catch (ShellException) when (ctx.Fs.IsDirectory(path)) { ctx.Stderr.WriteLine("sed: " + CommandSpec.Message("sed", "notRegularFile", ("file", f))); code = 4; continue; }
                catch (ShellException e) { ctx.Stderr.WriteLine("sed: " + CommandSpec.Message("sed", "openFailed", ("file", f), ("errno", e.Message[(e.Message.LastIndexOf(':') + 2)..]))); code = 2; continue; }
                var output = new StringWriter();
                var quitCode = await ExecuteAsync(cmds, new Input(original), output, quiet, ctx, ReadFile).ConfigureAwait(false);
                if (suffix.Length > 0)
                {
                    ctx.Fs.WriteAllText(ctx.ResolvePath(suffix.Contains('*') ? suffix.Replace("*", f[(f.LastIndexOf('/') + 1)..]) : f + suffix), original);
                }

                if (ctx.Fs.IsSymlink(path))
                {
                    ctx.Fs.Delete(path); // As with GNU sed -i, the edited text replaces the link, and the link's target stays as it was.
                }

                ctx.Fs.WriteAllText(path, output.ToString());
                ctx.Fs.SetModified(VirtualFileSystem.GetParent(path), ctx.Fs.Clock()); // GNU sed -i renames a new file into place, a change to the directory.
                if (quitCode is { } q)
                {
                    return q;
                }
            }
            return code;
        }
        bool error = false;
        if (files is [] or ["-"])
        {
            // Standard input alone is read a line at a time as it arrives, so `q` ends a pipeline's writer as in bash.
            return await ExecuteAsync(cmds, new Input(ctx.StdinBuffer), ctx.Stdout, quiet, ctx, ReadFile).ConfigureAwait(false) ?? 0;
        }

        // One file at a time, as it is reached: sed holds the file it reads, not all of them.
        var texts = Builtins.Inputs(ctx, files, () => error = true, streams: true).Select(i => i.Text);
        if (separate)
        {
            foreach (var t in texts)
            {
                if (await ExecuteAsync(cmds, new Input(t), ctx.Stdout, quiet, ctx, ReadFile).ConfigureAwait(false) is { } q)
                {
                    return q;
                }
            }
        }
        else if (await ExecuteAsync(cmds, new Input(texts), ctx.Stdout, quiet, ctx, ReadFile).ConfigureAwait(false) is { } q)
        {
            return q;
        }
        return files.Any(f => f != "-" && ctx.Fs.IsDirectory(ctx.ResolvePath(f))) ? 4 : error ? 2 : 0; // Exit code 4 means a read error (a directory).
    }

    /// <summary>
    /// Parses a sed script into a flat command list, in which <c>{ }</c> blocks and <c>b</c>/<c>t</c>/<c>T</c> labels become jump targets.
    /// </summary>
    /// <param name="parts">
    /// Each <c>-e</c> expression and <c>-f</c> file, with the place GNU names in an error (<c>-e expression #2</c>, <c>file x.sed</c>).
    /// </param>
    /// <param name="extended">Whether regular expressions are POSIX extended ones.</param>
    /// <returns>The parsed commands.</returns>
    private static List<Cmd> Parse(List<(string Text, string Where)> parts, bool extended)
    {
        var script = string.Join("\n", parts.Select(p => p.Text));
        var starts = new int[parts.Count];
        for (int k = 1; k < parts.Count; k++)
        {
            starts[k] = starts[k - 1] + parts[k - 1].Text.Length + 1;
        }

        var cmds = new List<Cmd>();
        var labels = new Dictionary<string, int>();
        var blocks = new Stack<(int Cmd, int At)>();
        Regex? lastRe = null;
        int i = 0, n = script.Length;

        // The place GNU gives for an error: how many characters of the expression were read at pos (or, for a file, the line).
        ShellException Fail(string message, int pos, bool charZero = false)
        {
            int k = 0;
            for (int s = 1; s < starts.Length; s++)
            {
                if (starts[s] < pos)
                {
                    k = s;
                }
            }

            pos = Math.Min(pos, starts[k] + parts[k].Text.Length);
            var where = parts[k].Where;
            var at = where.StartsWith("file ", StringComparison.Ordinal)
                ? $" line {1 + script.AsSpan(starts[k], pos - starts[k]).Count('\n')}"
                : $", char {(charZero ? 0 : pos - starts[k])}";
            return new ShellException($"{where}{at}: {message}");
        }

        void SkipBlanks() { while (i < n && script[i] is ' ' or '\t') { i++; } }

        // The what argument is "regex" (of s), "addr" (an address regex), "replacement" or "y". A regex's [brackets] may hold the delimiter.
        string ReadDelimited(char delim, string what)
        {
            bool regex = what is "regex" or "addr";
            bool inBracket = false;
            var sb = new StringBuilder();
            while (i < n && (script[i] != delim || inBracket))
            {
                char ch = script[i];
                if (ch == '\\' && i + 1 < n)
                {
                    if (script[i + 1] == delim)
                    {
                        sb.Append(delim);
                    }
                    else if (script[i + 1] == 'n' && regex)
                    {
                        sb.Append(@"\n");
                    }
                    else if (inBracket) { sb.Append(ch); i++; continue; } // A backslash is literal in brackets.
                    else
                    {
                        sb.Append(script, i, 2);
                    }

                    i += 2;
                    continue;
                }
                if (ch == '\n')
                {
                    break; // A newline in the replacement needs a backslash before it.
                }

                if (regex && !inBracket && ch == '[')
                {
                    sb.Append(ch);
                    i++;
                    if (i < n && script[i] == '^')
                    {
                        sb.Append(script[i++]);
                    }

                    if (i < n && script[i] == ']')
                    {
                        sb.Append(script[i++]);
                    }

                    inBracket = true;
                    continue;
                }
                if (inBracket && ch == '[' && i + 1 < n && script[i + 1] is ':' or '.' or '=' && script.IndexOf(script[i + 1] + "]", i + 2, StringComparison.Ordinal) is var close and >= 0
                    && script.IndexOf('\n', i, close - i) < 0)
                {
                    sb.Append(script, i, close + 2 - i);
                    i = close + 2;
                    continue;
                }
                if (ch == ']')
                {
                    inBracket = false;
                }

                sb.Append(ch);
                i++;
            }
            if (i >= n || script[i] != delim)
            {
                throw Fail(what switch { "addr" => CommandSpec.Message("sed", "unterminatedAddress"), "y" => CommandSpec.Message("sed", "unterminatedY"), _ => CommandSpec.Message("sed", "unterminatedS") }, i);
            }

            i++;
            return sb.ToString();
        }

        Regex CompileRegex(string text, RegexOptions options, int errorAt)
        {
            if (text.Length == 0)
            {
                return lastRe ?? throw Fail(CommandSpec.Message("sed", "noPreviousRegex"), errorAt);
            }

            if (Builtins.PosixRegexError(text, extended, grep: false) is { } error)
            {
                throw error == Builtins.ClassSyntax ? new ShellException(error, 4) : Fail(error, errorAt);
            }

            try { return lastRe = new Regex(Builtins.PosixToNet(text, extended), options, Shell.RegexTimeout); }
            catch (ArgumentException e) { throw Fail(CommandSpec.Message("sed", "invalidRegex", ("detail", e.Message)), errorAt); }
        }

        int ReadNumber()
        {
            int start = i;
            while (i < n && char.IsAsciiDigit(script[i]))
            {
                i++;
            }

            return int.Parse(script[start..i], CultureInfo.InvariantCulture);
        }

        Addr? ReadAddr(bool second)
        {
            if (i >= n)
            {
                return null;
            }

            char ch = script[i];
            if (second && ch is '+' or '~' && i + 1 < n && char.IsAsciiDigit(script[i + 1]))
            {
                i++;
                int count = ReadNumber();
                return ch == '+' ? new PlusAddr(count) : new MultAddr(count);
            }
            if (char.IsAsciiDigit(ch))
            {
                int num = ReadNumber();
                if (!second && i < n && script[i] == '~')
                {
                    i++;
                    return new StepAddr(num, i < n && char.IsAsciiDigit(script[i]) ? ReadNumber() : 0);
                }
                return num == 0 && !second ? new ZeroAddr() : new LineAddr(num);
            }
            if (ch == '$') { i++; return new LastAddr(); }
            if (ch == '/' || (ch == '\\' && i + 1 < n))
            {
                char delim = ch == '/' ? '/' : script[i + 1];
                i += ch == '/' ? 1 : 2;
                var text = ReadDelimited(delim, "addr");
                var options = RegexOptions.None;
                while (i < n && script[i] is 'I' or 'M')
                {
                    options |= script[i++] == 'I' ? RegexOptions.IgnoreCase : RegexOptions.Multiline;
                }

                SkipBlanks();
                return new RegexAddr(CompileRegex(text, options, i));
            }
            return null;
        }

        // A label also ends at a blank, and the next command may follow it directly (`bx;:x p`).
        string ReadLabel(bool blanks = true)
        {
            SkipBlanks();
            int start = i;
            while (i < n && script[i] is not (';' or '\n' or '}') && !(blanks && script[i] is ' ' or '\t'))
            {
                i++;
            }

            return blanks ? script[start..i] : script[start..i].Trim();
        }

        // The text for a, i and c: `a text` or `a\` NEWLINE text, where a trailing backslash continues the text.
        string ReadText()
        {
            SkipBlanks();
            if (i >= n)
            {
                throw Fail(CommandSpec.Message("sed", "expectedBackslash"), i);
            }

            if (script[i] == '\\')
            {
                i++;
                if (i < n && script[i] == '\n')
                {
                    i++;
                }
                else
                {
                    SkipBlanks();
                }
            }
            var sb = new StringBuilder();
            while (i < n && script[i] != '\n')
            {
                if (script[i] == '\\' && i + 1 < n) { sb.Append(script[i + 1]); i += 2; continue; }
                sb.Append(script[i++]);
            }
            return sb.ToString();
        }

        while (true)
        {
            while (i < n && (char.IsWhiteSpace(script[i]) || script[i] == ';'))
            {
                i++;
            }

            if (i >= n)
            {
                break;
            }

            if (script[i] == '#') { while (i < n && script[i] != '\n') { i++; } continue; }
            var c = new Cmd { A1 = ReadAddr(false) };
            if (c.A1 != null && i < n && script[i] == ',')
            {
                i++;
                SkipBlanks();
                c.A2 = ReadAddr(true) ?? throw Fail(CommandSpec.Message("sed", "unexpectedComma"), Math.Min(i + 1, n));
            }
            if (c.A1 is ZeroAddr && c.A2 is not RegexAddr)
            {
                throw Fail(CommandSpec.Message("sed", "lineZero"), Math.Min(i + 1, n));
            }

            SkipBlanks();
            if (i < n && script[i] == '!')
            {
                c.Negate = true;
                i++;
                SkipBlanks();
                if (i < n && script[i] == '!')
                {
                    throw Fail(CommandSpec.Message("sed", "multipleBang"), i + 1);
                }
            }
            if (i >= n)
            {
                throw Fail(CommandSpec.Message("sed", "missingCommand"), i);
            }

            char op = c.Op = script[i++];
            switch (op)
            {
                case '{': blocks.Push((cmds.Count, i)); break;
                case '}':
                    if (blocks.Count == 0)
                    {
                        throw Fail(CommandSpec.Message("sed", "unexpectedBrace"), i);
                    }

                    if (c.A1 != null)
                    {
                        throw Fail(CommandSpec.Message("sed", "braceAddresses"), i);
                    }

                    cmds[blocks.Pop().Cmd].Target = cmds.Count + 1;
                    break;
                case 's':
                    if (i >= n)
                    {
                        throw Fail(CommandSpec.Message("sed", "unterminatedS"), i);
                    }

                    char delim = script[i++];
                    var find = ReadDelimited(delim, "regex");
                    c.Repl = ParseReplacement(ReadDelimited(delim, "replacement"));
                    var options = RegexOptions.None;
                    bool numbered = false;
                    while (i < n)
                    {
                        char f = script[i];
                        if (char.IsAsciiDigit(f))
                        {
                            c.Nth = ReadNumber();
                            if (numbered)
                            {
                                throw Fail(CommandSpec.Message("sed", "multipleNumbers"), i);
                            }

                            if (c.Nth == 0)
                            {
                                throw Fail(CommandSpec.Message("sed", "zeroNumber"), i);
                            }

                            numbered = true;
                            continue;
                        }
                        if (!"gpiImMew".Contains(f))
                        {
                            break;
                        }

                        i++;
                        switch (f)
                        {
                            case 'g' when c.Global: throw Fail(CommandSpec.Message("sed", "multipleG"), i);
                            case 'p' when c.Print: throw Fail(CommandSpec.Message("sed", "multipleP"), i);
                            case 'g': c.Global = true; break;
                            case 'p': c.Print = true; break;
                            case 'i' or 'I': options |= RegexOptions.IgnoreCase; break;
                            case 'm' or 'M': options |= RegexOptions.Multiline; break;
                            case 'w' when script.IndexOf('\n', i) is var eol && script[i..(eol < 0 ? n : eol)].Trim().Length == 0:
                                throw Fail(CommandSpec.Message("sed", "missingFilename"), i);
                            default: throw Fail(CommandSpec.Message("sed", "flagNotSupported", ("flag", f.ToString())), i);
                        }
                    }
                    SkipBlanks();
                    if (i < n && script[i] is not (';' or '\n' or '}' or '#'))
                    {
                        throw Fail(CommandSpec.Message("sed", "unknownSOption"), i + 1);
                    }
                    // GNU compiles the regex once it has read the character that ends the command.
                    int compiledAt = i < n && script[i] is ';' or '\n' ? i + 1 : i;
                    c.Re = CompileRegex(find, options, compiledAt);
                    var maxRef = c.Repl.OfType<GroupPart>().Select(g => g.Group).DefaultIfEmpty(0).Max();
                    if (maxRef > c.Re.GetGroupNumbers().Length - 1)
                    {
                        throw Fail(CommandSpec.Message("sed", "invalidReference", ("number", maxRef.ToString())), compiledAt);
                    }

                    break;
                case 'y':
                    char yd = i < n ? script[i] : '\0';
                    i++;
                    var src = Builtins.Unescape(ReadDelimited(yd, "y"));
                    var dst = Builtins.Unescape(ReadDelimited(yd, "y"));
                    if (src.Length != dst.Length)
                    {
                        throw Fail(CommandSpec.Message("sed", "yLengths"), i);
                    }

                    for (int k = 0; k < src.Length; k++)
                    {
                        c.Table[src[k]] = dst[k];
                    }

                    break;
                case 'a' or 'i' or 'c': c.Text = ReadText(); break;
                case ':':
                    if (c.A1 != null)
                    {
                        throw Fail(CommandSpec.Message("sed", "colonAddresses"), i);
                    }

                    var label = ReadLabel();
                    if (label.Length == 0)
                    {
                        throw Fail(CommandSpec.Message("sed", "colonLabel"), i);
                    }

                    labels[label] = cmds.Count;
                    break;
                case 'b' or 't' or 'T': c.Label = ReadLabel(); break;
                case 'r' or 'R':
                    // The file name is the rest of the line, as in GNU sed.
                    SkipBlanks();
                    int nameStart = i;
                    while (i < n && script[i] != '\n')
                    {
                        i++;
                    }

                    c.Text = script[nameStart..i];
                    if (c.Text.Length == 0)
                    {
                        throw Fail(CommandSpec.Message("sed", "missingFilename"), i);
                    }

                    break;
                case 'v': ReadLabel(); break; // "Requires GNU sed VERSION" is always met.
                case 'q' or 'Q':
                    SkipBlanks();
                    c.Code = i < n && char.IsAsciiDigit(script[i]) ? ReadNumber() : 0;
                    break;
                default:
                    int at = i;
                    if (op is 'w' or 'W' && ReadLabel(blanks: false).Length == 0)
                    {
                        throw Fail(CommandSpec.Message("sed", "missingFilename"), i);
                    }

                    if (!"=dDgGhHnNpPxz".Contains(op))
                    {
                        throw Fail(CommandSpec.Message("sed", "unknownCommand", ("op", op.ToString())), at);
                    }

                    break;
            }
            cmds.Add(c);
            SkipBlanks();
            if (op is not ('{' or ':' or 'b' or 't' or 'T' or 'r' or 'R') && i < n && script[i] is not (';' or '\n' or '}' or '#'))
            {
                throw Fail(CommandSpec.Message("sed", "extraCharacters"), i + 1);
            }
        }
        if (blocks.Count > 0)
        {
            throw Fail(CommandSpec.Message("sed", "unmatchedBrace"), blocks.Peek().At, charZero: true);
        }

        foreach (var c in cmds.Where(c => c.Op is 'b' or 't' or 'T'))
        {
            if (c.Label.Length > 0 && !labels.ContainsKey(c.Label))
            {
                throw new ShellException(CommandSpec.Message("sed", "missingLabel", ("label", c.Label)), 4);
            }

            c.Target = c.Label.Length > 0 ? labels[c.Label] : cmds.Count;
        }
        return cmds;
    }

    /// <summary>
    /// Parses a sed replacement into literals, groups (<c>&amp;</c> is group 0), and the <c>\U \L \u \l \E</c> case markers.
    /// </summary>
    private static List<ReplPart> ParseReplacement(string r)
    {
        var parts = new List<ReplPart>();
        for (int i = 0; i < r.Length; i++)
        {
            char c = r[i];
            if (c == '\\' && i + 1 < r.Length)
            {
                char nx = r[++i];
                if (char.IsAsciiDigit(nx))
                {
                    parts.Add(new GroupPart(nx - '0'));
                }
                else if ("ULulE".Contains(nx))
                {
                    parts.Add(new CasePart(nx));
                }
                else
                {
                    parts.Add(new LitPart(nx switch { 'n' => "\n", 't' => "\t", 'r' => "\r", _ => nx.ToString() }));
                }
            }
            else
            {
                parts.Add(c == '&' ? new GroupPart(0) : new LitPart(c.ToString()));
            }
        }
        return parts;
    }

    /// <summary>
    /// Appends the replacement for <paramref name="m"/> to <paramref name="sb"/>, stopping at the string limit before it grows further.
    /// </summary>
    private static void Expand(List<ReplPart> parts, Match m, StringBuilder sb, long maxString)
    {
        char? mode = null, one = null;
        foreach (var p in parts)
        {
            if (p is CasePart cp)
            {
                if (cp.Op is 'U' or 'L' or 'E') { mode = cp.Op == 'E' ? null : cp.Op; one = null; }
                else
                {
                    one = cp.Op;
                }

                continue;
            }
            var text = p is GroupPart g ? (g.Group < m.Groups.Count ? m.Groups[g.Group].Value : "") : ((LitPart)p).Text;
            if (mode != null)
            {
                text = mode == 'U' ? text.ToUpperInvariant() : text.ToLowerInvariant();
            }

            if (one != null && text.Length > 0)
            {
                text = (one == 'u' ? char.ToUpperInvariant(text[0]) : char.ToLowerInvariant(text[0])) + text[1..];
                one = null;
            }
            if (sb.Length + (long)text.Length > maxString)
            {
                throw Shell.TooLarge("sed: pattern space", maxString, "process the input in smaller pieces");
            }

            sb.Append(text);
        }
    }

    private static (string Text, bool Changed) Substitute(Cmd c, string ps, long maxString)
    {
        var sb = new StringBuilder();
        int pos = 0, count = 0, prevEnd = -1;
        bool done = false;
        for (var m = c.Re!.Match(ps); m.Success; m = m.NextMatch())
        {
            if (m.Length == 0 && m.Index == prevEnd)
            {
                continue; // No empty match right after the previous match (in GNU, "abc" with s/b*/X/g gives XaXcX).
            }

            prevEnd = m.Index + m.Length;
            if (++count < c.Nth)
            {
                continue;
            }

            sb.Append(ps, pos, m.Index - pos);
            Expand(c.Repl, m, sb, maxString);
            pos = m.Index + m.Length;
            done = true;
            if (!c.Global)
            {
                break;
            }
        }
        if (!done)
        {
            return (ps, false);
        }

        sb.Append(ps, pos, ps.Length - pos);
        return (sb.ToString(), true);
    }

    private static bool Matches(Cmd c, string ps, int n, bool last)
    {
        bool Hit(Addr a) => a switch
        {
            LineAddr l => l.Line == n,
            LastAddr => last,
            RegexAddr r => r.Re.IsMatch(ps),
            StepAddr s => s.Step <= 0 ? n == s.First : n >= s.First && (n - s.First) % s.Step == 0,
            ZeroAddr => n == 1,
            _ => false,
        };
        bool result;
        if (c.A1 == null)
        {
            result = true;
        }
        else if (c.A2 == null)
        {
            result = Hit(c.A1);
        }
        else if (c.InRange)
        {
            bool ended = c.A2 switch
            {
                LineAddr l => n >= l.Line,
                PlusAddr => n >= c.RangeEnd,
                MultAddr mu => mu.Count <= 0 || n % mu.Count == 0,
                var a2 => Hit(a2),
            };
            c.InRange = !ended;
            result = true;
        }
        else if (Hit(c.A1))
        {
            if (c.A1 is ZeroAddr)
            {
                c.InRange = !Hit(c.A2);
            }
            else
            {
                switch (c.A2)
                {
                    case LineAddr l: c.InRange = l.Line > n; break;
                    case PlusAddr p: c.RangeEnd = n + p.Count; c.InRange = p.Count > 0; break;
                    case MultAddr mu: c.InRange = mu.Count > 0 && n % mu.Count != 0; break;
                    case LastAddr: c.InRange = !last; break;
                    default: c.InRange = true; break;
                }
            }

            result = true;
        }
        else
        {
            result = false;
        }

        return result != c.Negate;
    }

    /// <summary>
    /// sed's input: the lines of a text, or of standard input as they arrive. It reads one line ahead, to know the last one.
    /// </summary>
    private sealed class Input
    {
        private List<string>? _lines;
        private bool _trailing;
        private readonly IEnumerator<string>? _texts; // The files still to read, one after another as one input.
        private readonly StdinBuffer? _stdin;
        private int _at;
        private string? _next;
        private bool _nextTerminated, _lastTerminated = true, _ended;

        public Input(string text) => (this._lines, this._trailing) = (Builtins.SplitLines(text), text.EndsWith('\n'));

        public Input(IEnumerable<string> texts) => (this._lines, this._trailing, this._texts) = ([], true, texts.GetEnumerator());

        public Input(StdinBuffer stdin) => this._stdin = stdin;

        public bool AtEnd => this._lines != null ? !this.More() : this.Peek() == null;

        /// <summary>
        /// Gets whether the last line taken ended with a newline. A file's last line does when another file's lines follow it,
        /// as when the files are read as one.
        /// </summary>
        public bool Trailing => this._lines != null ? this.More() || this._trailing : this._lastTerminated;

        // Whether a line is left, reading the next file when this one is used up.
        private bool More()
        {
            while (this._at >= this._lines!.Count && this._texts?.MoveNext() == true)
            {
                var text = this._texts.Current;
                this._trailing = true; // Another file follows the last line read, so it ended.
                if (text.Length > 0)
                {
                    (this._lines, this._at, this._trailing) = (Builtins.SplitLines(text), 0, text.EndsWith('\n'));
                }
            }

            return this._at < this._lines.Count;
        }

        public string Next()
        {
            if (this._lines != null)
            {
                this.More();
                return this._lines[this._at++];
            }

            var line = this.Peek()!;
            (this._next, this._lastTerminated) = (null, this._nextTerminated);
            return line;
        }

        private string? Peek()
        {
            if (this._next == null && !this._ended)
            {
                this._next = this._stdin!.ReadLine();
                this._nextTerminated = this._stdin.LastTerminated;
                this._ended = this._next == null;
            }

            return this._next;
        }
    }

    /// <summary>
    /// Runs a parsed script over its input.
    /// </summary>
    /// <param name="readFile">
    /// Returns a file's text for <c>r</c> and <c>R</c>, or <see langword="null"/> when it can't be read (sed then adds nothing).
    /// </param>
    /// <returns>The <c>q</c> or <c>Q</c> exit code if the script quit; otherwise, <see langword="null"/>.</returns>
    private static async Task<int?> ExecuteAsync(List<Cmd> cmds, Input input, TextWriter output, bool quiet, CommandContext ctx, Func<string, string?> readFile)
    {
        long maxString = ctx.Budget.MaxBytes, steps = 0; // A run's own steps: other commands' don't count against its limit.
        var rLines = new Dictionary<string, Queue<string>>(); // For R, each file's lines that are not used yet.
        foreach (var c in cmds)
        {
            c.InRange = false;
        }

        var hold = "";
        int n = 0;
        bool pendingNewline = false;

        void Write(string s, bool fromInput = false)
        {
            if (pendingNewline) { output.Write('\n'); pendingNewline = false; }
            output.Write(s);
            // The last input line had no newline, so don't invent one (unless more output follows).
            if (fromInput && input.AtEnd && !input.Trailing)
            {
                pendingNewline = true;
            }
            else
            {
                output.Write('\n');
            }
        }

        int? exitCode = null;
        var ps = "";
        bool reread = true;
        while (exitCode == null)
        {
            if (reread)
            {
                await Shell.YieldAsync(output).ConfigureAwait(false); // What it printed so far goes to a pipe's reader first.
                if (input.AtEnd)
                {
                    break;
                }

                ps = input.Next();
                n++;
            }
            reread = true;
            var appends = new List<(string Text, bool Raw)>(); // a and R add a line; r adds a file as it is.
            bool tflag = false, autoprint = !quiet;
            for (int pc = 0; pc < cmds.Count;)
            {
                ctx.Step(); // The call's time limit, or `timeout`.
                if (++steps > 10_000_000)
                {
                    throw new ShellException(CommandSpec.Message("sed", "tooManySteps"));
                }

                if (ps.Length > maxString || hold.Length > maxString)
                {
                    throw Shell.TooLarge("sed: pattern space", maxString, "process the input in smaller pieces");
                }

                var c = cmds[pc++];
                if (!Matches(c, ps, n, input.AtEnd))
                {
                    if (c.Op == '{')
                    {
                        pc = c.Target;
                    }

                    continue;
                }
                bool stop = false;
                switch (c.Op)
                {
                    case 's':
                        (ps, var changed) = Substitute(c, ps, maxString);
                        if (changed)
                        {
                            tflag = true; if (c.Print)
                            {
                                Write(ps, true);
                            }
                        }
                        break;
                    case 'p': Write(ps, true); break;
                    case 'P': Write(ps.Split('\n', 2)[0], true); break;
                    case 'd': autoprint = false; stop = true; break;
                    case 'D':
                        autoprint = false;
                        stop = true;
                        if (ps.Contains('\n')) { ps = ps[(ps.IndexOf('\n') + 1)..]; reread = false; }
                        break;
                    case 'n':
                        if (input.AtEnd) { stop = true; break; } // With no next line, GNU sed ends here and prints the pattern space.
                        if (!quiet)
                        {
                            Write(ps, true);
                        }

                        WriteAppends(appends);
                        ps = input.Next();
                        n++;
                        break;
                    case 'N':
                        if (input.AtEnd) { stop = true; break; }
                        ps += "\n" + input.Next();
                        n++;
                        break;
                    case 'g': ps = hold; break;
                    case 'G': ps += "\n" + hold; break;
                    case 'h': hold = ps; break;
                    case 'H': hold += "\n" + ps; break;
                    case 'x': (ps, hold) = (hold, ps); break;
                    case 'z': ps = ""; break;
                    case 'y': ps = string.Concat(ps.Select(ch => c.Table.TryGetValue(ch, out var r) ? r : ch)); break;
                    case '=': Write(n.ToString(CultureInfo.InvariantCulture)); break;
                    case 'a': appends.Add((c.Text, false)); break;
                    case 'r': if (readFile(c.Text) is { Length: > 0 } content) { appends.Add((content, true)); } break;
                    case 'R':
                        if (!rLines.TryGetValue(c.Text, out var queue))
                        {
                            rLines[c.Text] = queue = new(readFile(c.Text) is { } all ? Builtins.SplitLines(all) : []);
                        }

                        if (queue.TryDequeue(out var line))
                        {
                            appends.Add((line, false));
                        }

                        break;
                    case 'i': Write(c.Text); break;
                    case 'c':
                        if (c.A2 == null || !c.InRange || c.Negate)
                        {
                            Write(c.Text);
                        }

                        autoprint = false;
                        stop = true;
                        break;
                    case 'b': pc = c.Target; break;
                    case 't': if (tflag) { tflag = false; pc = c.Target; } break;
                    case 'T':
                        if (!tflag)
                        {
                            pc = c.Target;
                        }
                        else
                        {
                            tflag = false;
                        }
                        break;
                    case 'q': exitCode = c.Code; stop = true; break;
                    case 'Q': exitCode = c.Code; autoprint = false; stop = true; break;
                }
                if (stop)
                {
                    break;
                }
            }
            if (autoprint)
            {
                Write(ps, true);
            }

            WriteAppends(appends);
        }
        return exitCode;

        void WriteAppends(List<(string Text, bool Raw)> appends)
        {
            foreach (var (t, raw) in appends)
            {
                if (!raw) { Write(t); continue; }
                if (pendingNewline) { output.Write('\n'); pendingNewline = false; }
                output.Write(t);
            }
            appends.Clear();
        }
    }
}

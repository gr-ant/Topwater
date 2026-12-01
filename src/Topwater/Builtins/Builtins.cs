// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Topwater;

/// <summary>
/// A small getopt-style argument parser shared by the built-ins.
/// </summary>
internal sealed class Args
{
    public readonly HashSet<char> Flags = [];
    public readonly Dictionary<char, string> Values = [];
    public readonly List<string> Positional = [];

    public bool Has(char c) => this.Flags.Contains(c);
    public string? Value(char c) => this.Values.GetValueOrDefault(c);
    public readonly Dictionary<char, List<string>> Every = [];  // Each value of a repeated option, in order.
    public IReadOnlyList<string> All(char c) => this.Every.TryGetValue(c, out var l) ? l : [];

    private void Put(char c, string v)
    {
        this.Values[c] = v;
        if (!this.Every.TryGetValue(c, out var l))
        {
            this.Every[c] = l = [];
        }

        l.Add(v);
    }

    /// <summary>
    /// Parses a command's arguments.
    /// </summary>
    /// <param name="args">The arguments to parse.</param>
    /// <param name="flags">The allowed boolean short flags, for example <c>"rfi"</c>.</param>
    /// <param name="valued">The short options that take a value, for example <c>"n"</c>.</param>
    /// <param name="longs">The long-option aliases, for example <c>"recursive=r,ignore-case=i"</c>.</param>
    /// <returns>The parsed flags, option values and positional arguments.</returns>
    /// <exception cref="UsageException">An option is unknown or is missing its value.</exception>
    public static Args Parse(IReadOnlyList<string> args, string flags = "", string valued = "", string longs = "")
    {
        var map = longs.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('=')).ToDictionary(x => x[0], x => x[1][0]);
        var r = new Args();
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--") { r.Positional.AddRange(args.Skip(i + 1)); break; }
            if (a.StartsWith("--"))
            {
                var name = a[2..];
                string? inline = null;
                if (name.IndexOf('=') is var eq and > 0) { inline = name[(eq + 1)..]; name = name[..eq]; }
                if (!map.TryGetValue(name, out var c))
                {
                    throw new UsageException(CommandSpec.Format(CommandSpec.Getopt.UnrecognizedOption, ("option", a)));
                }

                if (valued.Contains(c))
                {
                    r.Put(c, inline ?? (i + 1 < args.Count ? args[++i] : throw new UsageException(CommandSpec.Format(CommandSpec.Getopt.MissingLongArgument, ("option", name)))));
                }
                else
                {
                    r.Flags.Add(c);
                }

                continue;
            }
            if (a.Length < 2 || a[0] != '-') { r.Positional.Add(a); continue; }
            for (int k = 1; k < a.Length; k++)
            {
                char c = a[k];
                if (valued.Contains(c))
                {
                    r.Put(c, k + 1 < a.Length ? a[(k + 1)..] : i + 1 < args.Count ? args[++i] : throw new UsageException(CommandSpec.Format(CommandSpec.Getopt.MissingShortArgument, ("option", c.ToString()))));
                    break;
                }
                if (!flags.Contains(c))
                {
                    throw new UsageException(CommandSpec.Format(CommandSpec.Getopt.InvalidOption, ("option", c.ToString())));
                }

                r.Flags.Add(c);
            }
        }
        return r;
    }

    /// <summary>
    /// Parses with the command's option table from spec/.
    /// </summary>
    /// <param name="args">The arguments to parse.</param>
    /// <param name="spec">The command's spec entry, which supplies the option table.</param>
    /// <returns>The parsed flags, option values and positional arguments.</returns>
    /// <exception cref="InvalidOperationException">The command parses its own arguments and has no option table.</exception>
    /// <exception cref="UsageException">An option is unknown or is missing its value.</exception>
    public static Args Parse(IReadOnlyList<string> args, CommandSpec.Entry spec)
    {
        var (flags, valued, longs) = spec.Options ?? throw new InvalidOperationException($"{spec.Name} parses its own arguments");
        return Parse(args, flags, valued, longs);
    }

    /// <summary>
    /// Rewrites <c>-5</c> into <c>-n 5</c>, as head, tail and xargs accept.
    /// </summary>
    /// <param name="args">The arguments to rewrite.</param>
    /// <returns>The arguments with numeric shorthands expanded.</returns>
    public static List<string> NumericShorthand(IReadOnlyList<string> args)
    {
        var result = new List<string>();
        foreach (var a in args)
        {
            bool isValue = result.Count > 0 && result[^1] is "-n" or "-c" or "--lines" or "--bytes";
            if (a.Length > 1 && a[0] == '-' && a.Skip(1).All(char.IsDigit) && !isValue)
            {
                result.AddRange(["-n", a[1..]]);
            }
            else
            {
                result.Add(a);
            }
        }
        return result;
    }
}

internal static partial class Builtins
{
    public static void RegisterAll(Shell shell)
    {
        RegisterScriptingCommands(shell);
        RegisterVariableCommands(shell);
        RegisterProcessCommands(shell);
        RegisterSystemCommands(shell);
        RegisterPathCommands(shell);
        RegisterFileCommands(shell);
        RegisterTextCommands(shell);
        Awk.Register(shell);
        Jq.Register(shell);
        Bc.Register(shell);
        Yes.Register(shell);
        RegisterBinaryCommands(shell);
        RegisterArchiveCommands(shell);
        RegisterDocumentCommands(shell);
        RegisterWebCommands(shell);
        Git.Register(shell);
        RegisterMountCommands(shell);
    }

    /// <summary>
    /// Handles <c>tool --version</c> and <c>tool --help</c> for built-ins, so probing them looks like a real system.
    /// </summary>
    /// <returns><see langword="true"/> when <paramref name="arg"/> was a standard option and was answered.</returns>
    internal static bool StandardOption(CommandContext ctx, RegisteredCommand cmd, string arg)
    {
        if (arg is not ("--version" or "--help") || !CommandSpec.Commands.TryGetValue(cmd.Name, out var spec) || !spec.StandardOptions)
        {
            return false;
        }

        if (arg == "--version")
        {
            ctx.Stdout.WriteLine(spec.Version);
        }
        else
        {
            ctx.Stdout.Write(cmd.Usage ?? $"Usage: {cmd.Name} [OPTION]... [ARG]...\n{cmd.Description}.\n");
        }

        return true;
    }

    internal static List<string> SplitLines(string text)
    {
        var lines = text.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1] == "")
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    internal static void WriteLines(TextWriter w, IEnumerable<string> lines)
    {
        foreach (var l in lines)
        {
            w.Write(l + "\n");
        }
    }

    /// <summary>
    /// Reads each file argument, or standard input when there are none or for <c>-</c>, reporting missing files to standard error.
    /// </summary>
    /// <remarks>
    /// A command that keeps what it read while it reads the next file counts it against the call's string limit (see
    /// <see cref="CommandContext.TakeInput"/>); one that is done with each input before the next passes <paramref name="streams"/>.
    /// </remarks>
    internal static IEnumerable<(string Name, string Text)> Inputs(CommandContext ctx, IReadOnlyList<string> files, Action onError, bool quiet = false, bool streams = false) =>
        Inputs(ctx, files, onError, ctx.Fs.ReadPipeText, () => ctx.StdinText, quiet, streams, t => t.Length);

    /// <summary>
    /// Reads each file argument, or standard input when there are none or for <c>-</c>, a line at a time; standard input's lines
    /// as they arrive, so a filter in a pipeline holds one line, not all of its input. Each line keeps its newline, so a last
    /// line without one can be told apart.
    /// </summary>
    internal static IEnumerable<string> InputLines(CommandContext ctx, IReadOnlyList<string> files, Action onError)
    {
        foreach (var f in files.Count == 0 ? ["-"] : files)
        {
            if (f == "-")
            {
                while (ctx.StdinBuffer.ReadLine() is { } line)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    yield return ctx.StdinBuffer.LastTerminated ? line + "\n" : line;
                }

                continue;
            }

            foreach (var (_, text) in Inputs(ctx, [f], onError, streams: true))
            {
                for (int at = 0; at < text.Length;)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    int nl = text.IndexOf('\n', at), end = nl < 0 ? text.Length : nl + 1;
                    yield return text[at..end];
                    at = end;
                }
            }
        }
    }

    /// <summary>
    /// Works like <see cref="Inputs(CommandContext, IReadOnlyList{string}, Action, bool, bool)"/>, but yields the exact bytes,
    /// standard input's too (see <see cref="ByteText"/>).
    /// </summary>
    internal static IEnumerable<(string Name, byte[] Text)> InputBytes(CommandContext ctx, IReadOnlyList<string> files, Action onError, bool streams = false) =>
        Inputs(ctx, files, onError, ctx.Fs.ReadAllBytes, () => ByteText.Encode(ctx.StdinText), false, streams, b => b.Length);

    private static IEnumerable<(string Name, T Text)> Inputs<T>(CommandContext ctx, IReadOnlyList<string> files, Action onError, Func<string, T> read, Func<T> stdin, bool quiet, bool streams, Func<T, long> size)
    {
        foreach (var f in files.Count == 0 ? ["-"] : files)
        {
            if (f == "-")
            {
                ctx.TakeInput(0, streams);
                yield return ("(standard input)", stdin());
                continue;
            }

            T text;
            try { text = read(ctx.ResolvePath(f)); }
            catch (ShellException e)
            {
                if (!quiet)
                {
                    ctx.Stderr.WriteLine($"{ctx.Name}: {CannotRead(ctx.Name, f, e.Message[(e.Message.LastIndexOf(':') + 2)..])}");
                }

                onError();
                continue;
            }

            ctx.TakeInput(size(text), streams);
            yield return (f, text);
        }
    }

    /// <summary>
    /// Formats a bad command line the way GNU tools report one: the problem, then a pointer to <c>--help</c>.
    /// </summary>
    internal static string UsageError(string cmd, string message)
    {
        var (shown, tryHelp) = CommandSpec.Commands.TryGetValue(cmd, out var spec) ? (spec.ReportsAs, spec.TryHelp) : (cmd, $"Try '{cmd} --help' for more information.\n");
        return (message.Length > 0 ? $"{shown}: {message}\n" : "") + tryHelp;
    }

    /// <summary>
    /// Gets the message that follows <c>NAME: </c> when an input file can't be read, worded the way each GNU tool words it.
    /// </summary>
    internal static string CannotRead(string cmd, string f, string why) =>
        CommandSpec.Message(cmd, why == "Is a directory" && CommandSpec.Of(cmd).Messages.ContainsKey("readDirectory") ? "readDirectory" : "openFailed", ("file", f), ("errno", why));

    /// <summary>
    /// Quotes a file name for a GNU message: as it is when plain, otherwise shell-quoted like <see cref="QuoteAlways"/>.
    /// </summary>
    internal static string Quote(string s) =>
        s.Length > 0 && s[0] is not ('~' or '#') && !s.Any(c => c < 32 || c == 127 || " !\"$&'()*;<>?[\\^`|=:".Contains(c)) ? s : QuoteAlways(s);

    /// <summary>
    /// Shell-quotes a file name even when it is plain, as in <c>'nope'</c>, <c>"it's"</c> and <c>'a'$'\t''b'</c>.
    /// </summary>
    internal static string QuoteAlways(string s)
    {
        if (s.Any(c => c < 32 || c == 127))
        {
            // Each control character becomes its own $'\t' piece between the quoted runs.
            var sb = new StringBuilder();
            foreach (var run in Regex.Split(s, @"([\x00-\x1f\x7f])"))
            {
                if (run.Length == 1 && (run[0] < 32 || run[0] == 127))
                {
                    sb.Append("$'\\").Append(run[0] switch { '\t' => "t", '\n' => "n", '\r' => "r", _ => Convert.ToString(run[0], 8).PadLeft(3, '0') }).Append('\'');
                }
                else if (run.Length > 0)
                {
                    sb.Append(QuoteAlways(run));
                }
            }

            return sb.ToString();
        }
        return s.Contains('\'') && !s.Any(c => c is '"' or '$' or '`' or '\\' or '!') ? $"\"{s}\"" : "'" + s.Replace("'", "'\\''") + "'";
    }

    /// <summary>
    /// Quotes a value the way GNU tools quote one in a UTF-8 locale: ‘x’.
    /// </summary>
    internal static string QuoteL(string s) => $"‘{s}’";

    /// <summary>
    /// Gets why a program-running command (env, timeout) can't execute <paramref name="cmd"/>, or <see langword="null"/> when it can.
    /// </summary>
    /// <remarks>
    /// Such a command runs programs only, so a name must be a file on PATH; with no PATH set, /bin and /usr/bin are searched,
    /// as execvp does.
    /// </remarks>
    /// <param name="ctx">The calling command's context.</param>
    /// <param name="cmd">The program name or path to run.</param>
    /// <param name="path">Set to where the program was found, or <see langword="null"/>.</param>
    /// <returns>The error text, or <see langword="null"/> when the program can run.</returns>
    internal static string? ExecFailure(CommandContext ctx, string cmd, out string? path)
    {
        var sh = ctx.Shell;
        path = cmd.Contains('/') ? cmd
            : sh.Environment.ContainsKey("PATH") ? sh.SearchPath(cmd)
            : new[] { "/bin/", "/usr/bin/" }.Select(d => d + cmd).FirstOrDefault(p => ctx.Fs.IsFile(p));
        if (path == null)
        {
            return sh.IsAppOnly(cmd) ? null : CommandSpec.Errno.ENOENT;
        }

        var abs = ctx.ResolvePath(path);
        return !ctx.Fs.Exists(abs) ? ctx.Fs.WhyMissing(abs) : !ctx.Fs.IsFile(abs) || !ctx.Fs.CanExecute(abs) ? CommandSpec.Errno.EACCES : null;
    }
}

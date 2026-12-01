// Copyright (c) Grant Miller. Licensed under the MIT License.

// The shell's simple commands, Invoke, script files, PATH and hash lookup, and functions. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Parsing;

namespace Topwater;

public sealed partial class Shell
{
    // ---------- simple commands ----------

    private static bool IsDeclaration(Word w) => w.UnquotedLiteral is "local" or "declare" or "typeset" or "readonly" or "export";

    private async Task<int> ExecSimpleAsync(SimpleCommand c, Io io, CancellationToken ct)
    {
        this._state.Lineno = c.Line;
        if (this.Traps.Count > 0 && !this._state.InDebugTrap && this.Traps.TryGetValue("DEBUG", out var debug) && debug.Length > 0)
        {
            // shortcut: the DEBUG trap runs only before simple commands, not before (( )), [[ ]], for and case.
            this._state.InDebugTrap = true;
            var status = this.LastExitCode;
            var statusLabel = this.Labels?.Status ?? default;
            try { await this.RunScriptTextAsync(debug, io, subshell: false, ct).ConfigureAwait(false); }
            finally { this._state.InDebugTrap = false; this.LastExitCode = status; this.RestoreStatusLabel(statusLabel); }
        }
        var words = c.Words;
        bool declaration = words.Count > 1 && IsDeclaration(words[0]);
        if (declaration && !words[0].Is("export") && await this.DeclareArraysAsync(words, io, ct).ConfigureAwait(false) is { } rest)
        {
            if (rest.Count == 1)
            {
                return 0;
            }

            words = rest;
        }
        var argv = declaration ? await this.ExpandDeclarationAsync(words, io, ct).ConfigureAwait(false) : await this.ExpandWordsAsync(words, io, ct).ConfigureAwait(false);
        var assigned = new List<(string Name, string Value, bool Append)>();
        foreach (var a in c.Assignments)
        {
            try
            {
                if (a.Elements != null || a.Index != null) { await this.AssignArrayAsync(a, io, ct).ConfigureAwait(false); continue; }
                var v = await this.ExpandAssignmentAsync(a.Value, io, ct).ConfigureAwait(false);
                if (this.Xtrace)
                {
                    io.Err.WriteLine($"+ {a.Name}{(a.Append ? "+=" : "=")}{TraceQuote(v)}");
                }

                if (words.Count > 0) { assigned.Add((a.Name, v, a.Append)); continue; }
                // With no command, assignments apply left to right, so IFS=, parts=($csv) splits on the comma.
                this.SetVar(a.Name, v, a.Append);
            }
            catch (ShellException e) when (words.Count == 0 && e.Message.EndsWith("readonly variable"))
            {
                io.Err.WriteLine($"{this.ErrPrefix}{e.Message}");
                throw new ExitSignal(1); // As in bash, assigning a read-only variable ends the script.
            }
        }

        if (argv.Count == 0)
        {
            foreach (var (k, v, append) in assigned)
            {
                this.SetVar(k, v, append);
            }
            // Only a command substitution leaves its exit code behind; `$empty` alone is a successful no-op.
            return c.Words.Concat(c.Assignments.Select(a => a.Value)).Any(w => w.Parts.Any(p => p is CommandSubPart)) ? this.LastExitCode : 0;
        }

        if (this.Aliases.TryGetValue(argv[0], out var alias))
        {
            // An alias that holds a pipeline or a list is shell text, not just words.
            if (assigned.Count == 0 && alias.IndexOfAny(['|', ';', '&', '<', '>']) >= 0 && this.Aliases.Remove(argv[0]))
            {
                try { return await this.RunScriptTextAsync(alias + " " + string.Join(' ', argv.Skip(1).Select(Printf.ShellQuote)), io, subshell: false, ct).ConfigureAwait(false); }
                finally { this.Aliases[argv[0]] = alias; }   // The alias is removed while it runs so it can't expand itself.
            }

            argv = [.. await this.ExpandWordsAsync(Parser.ParseWords(alias), io, ct).ConfigureAwait(false), .. argv.Skip(1)];
        }
        if (this.Xtrace)
        {
            io.Err.WriteLine("+ " + string.Join(' ', argv.Select(TraceQuote)));
        }

        try
        {
            if (assigned.Count == 0)
            {
                return await this.InvokeAsync(argv, io, ct, typed: true).ConfigureAwait(false);
            }

            // In VAR=x cmd, the variable exists only for that command.
            var saved = assigned.ToDictionary(a => a.Name, a => (Value: this.Environment.TryGetValue(a.Name, out var v) ? v : null, Attrs: this.VarAttrs.GetValueOrDefault(a.Name)));
            foreach (var (k, v, append) in assigned)
            {
                this.Environment[k] = append ? this.Environment.GetValueOrDefault(k) + v : v;
                this.SetAttrs(k, "x"); // The variable is exported to the command.
            }
            try { return await this.InvokeAsync(argv, io, ct, typed: true).ConfigureAwait(false); }
            finally
            {
                foreach (var (k, (v, attrs)) in saved)
                {
                    if (v == null)
                    {
                        this.Environment.Remove(k);
                    }
                    else
                    {
                        this.Environment[k] = v;
                    }

                    if (attrs == null)
                    {
                        this.VarAttrs.Remove(k);
                    }
                    else
                    {
                        this.VarAttrs[k] = attrs;
                    }
                }
            }
        }
        finally { this._state.LastArg = argv[^1]; }
    }

    /// <summary>
    /// Expands the arguments of a declaration such as <c>local x="a b" y=$(cmd)</c>: arguments that look like assignments are
    /// expanded as assignments, without word splitting.
    /// </summary>
    private async Task<List<string>> ExpandDeclarationAsync(List<Word> words, Io io, CancellationToken ct)
    {
        var argv = new List<string>();
        foreach (var w in words)
        {
            if (argv.Count > 0 && Parser.TryAssignment(w) is { Elements: null, Index: null } a)
            {
                argv.Add(a.Name + (a.Append ? "+=" : "=") + await this.ExpandAssignmentAsync(a.Value, io, ct).ConfigureAwait(false));
            }
            else
            {
                argv.AddRange(await this.ExpandWordsAsync([w], io, ct).ConfigureAwait(false));
            }
        }
        return argv;
    }

    /// <summary>
    /// Writes bash's own "command not found" line and nothing else, since the tool description already points at <c>help</c>.
    /// </summary>
    private void ReportNotFound(Io io, string name) =>
        io.Err.WriteLine(this.ErrPrefix + CommandSpec.Format(CommandSpec.Diagnostics.CommandNotFound, ("command", name)));

    // ---------- invoke ----------

    /// <summary>
    /// Runs a command by name: a function, a builtin or a program file.
    /// </summary>
    /// <param name="skipFunctions">
    /// <see langword="true"/> for <c>command ls</c> or <c>builtin cd</c>: run the command itself even when a function has its name.
    /// </param>
    internal async Task<int> InvokeAsync(IReadOnlyList<string> argv, Io io, CancellationToken ct, bool skipFunctions = false, bool typed = false)
    {
        var name = argv[0];
        if (!skipFunctions && this.Functions.TryGetValue(name, out var fn))
        {
            this.StateFromArguments(typed);
            return await this.CallFunctionAsync(fn.Body, argv, io, ct).ConfigureAwait(false);
        }

        if (name.Contains('/'))
        {
            var path = this.ResolvePath(name);
            if (VirtualFileSystem.GetParent(path) is "/usr/bin" or "/bin" or "/usr/local/bin" && this._commands.ContainsKey(VirtualFileSystem.GetName(path)))
            {
                name = VirtualFileSystem.GetName(path);
            }
            else
            {
                return await this.RunScriptFileAsync(name, path, argv, io, ct).ConfigureAwait(false);
            }
        }
        else if (!Builtins.IsShellBuiltin(this, name) && !this.IsUnfiled(name))
        {
            if (this.HashLookup(name) is not { } found)
            {
                found = this.SearchPath(name);
                if (found == null)
                {
                    if (this.Environment.GetValueOrDefault("PATH", "") == "")
                    {
                        io.Err.WriteLine($"{this.ErrPrefix}{name}: No such file or directory");
                    }
                    else
                    {
                        this.ReportNotFound(io, name);
                    }

                    return 127;
                }
                if (found.Contains('/'))
                {
                    this.Hashed[name] = (found, 1); // bash leaves a name found through an empty PATH entry out of the table.
                }
            }
            if (this.StubCommand(found) is not { } registered)
            {
                return await this.RunScriptFileAsync(found, this.ResolvePath(found), [found, .. argv.Skip(1)], io, ct).ConfigureAwait(false);
            }

            name = registered;
        }
        if (!this._commands.TryGetValue(name, out var cmd))
        {
            this.ReportNotFound(io, argv[0]);
            return 127;
        }
        var ctx = new CommandContext(this, name, argv.Skip(1).ToList(), io.Stdin, io.Out, io.Err, ct) { Fds = io.Fds };
        if (argv.Count == 2 && this._builtinNames?.Contains(name) == true && Builtins.StandardOption(ctx, cmd, argv[1]))
        {
            return 0;
        }

        var mounts = this._mounts.Items.Count > 0 ? this._mounts : null;
        if (mounts != null)
        {
            await mounts.BeforeAsync(name, argv, io.Err, cancellationToken: ct).ConfigureAwait(false);
        }

        if (this.Labels is { } labels && labels.Options.Programs?.TryGetValue(name, out var programLabel) == true)
        {
            labels.Read(programLabel, name); // What the program prints carries its label.
        }

        if (Builtins.IsShellBuiltin(this, name))
        {
            this.StateFromArguments(typed);
        }

        // Commands that run commands (timeout, xargs, env, command, time, sudo, exec) nest one command's run inside another's,
        // with no script or function between them: 5,000 nested timeouts overflowed the stack. Only commands count, not
        // function calls, which have their own limit; async-local, so each pipeline stage counts its own.
        if (s_commandDepth.Value >= MaxCommandDepth)
        {
            throw new LimitExceeded("maximum nesting level exceeded", "nesting");
        }

        CheckStack();
        long held = argv.Sum(a => (long)a.Length);
        this._state.HeldArgs += held; // A stage that waits while it runs holds them (see Suspend).
        s_commandDepth.Value++;
        try { return await this.RunHandlerAsync(cmd, ctx, name, io).ConfigureAwait(false); }
        finally
        {
            s_commandDepth.Value--;
            this._state.HeldArgs -= held;
            this.Budget.Release(ctx.HeldInput);
            if (mounts != null && DateTime.UtcNow < this._callDeadline && !ct.IsCancellationRequested)
            {
                await mounts.AfterAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private static readonly AsyncLocal<int> s_commandDepth = new();
    private const int MaxCommandDepth = 256;

    /// <summary>
    /// Raises the call floor by the running command's label before a shell builtin or a function that another program runs
    /// (<c>xargs</c>, <c>find -exec</c>, <c>env</c>, <c>timeout</c>, <c>command</c>), since its arguments can then come from
    /// data rather than command text, and it may turn them into shell state (<c>printf -v</c>, <c>declare</c>, <c>cd</c>). A
    /// command typed in the call has arguments the floor already covers (docs/labels.md).
    /// </summary>
    private void StateFromArguments(bool typed)
    {
        if (!typed)
        {
            this.Labels?.RaiseFloor(this.Labels.Current);
        }
    }

    private async Task<int> RunHandlerAsync(RegisteredCommand cmd, CommandContext ctx, string name, Io io)
    {
        try
        {
            int code = await cmd.Handler(ctx).ConfigureAwait(false);
            if (!Builtins.IsShellBuiltin(this, name))
            {
                await YieldAsync(ctx.Stdout).ConfigureAwait(false); // A program's last write fails if its reader goes before taking it.
            }

            return code;
        }
        catch (OperationCanceledException) { throw; }
        catch (BrokenPipe) when (!Builtins.IsShellBuiltin(this, name)) { return 141; } // SIGPIPE ends the program, not the shell that ran it.
        catch (ControlFlow) { throw; }
        catch (UsageException e) when (!Builtins.IsShellBuiltin(this, name))
        {
            io.Err.Write(Builtins.UsageError(name, e.Message));
            return CommandSpec.Commands.TryGetValue(name, out var spec) ? spec.UsageExitCode : 1;
        }
        catch (ShellException e)
        {
            io.Err.WriteLine($"{(e is UsageException || Builtins.IsShellBuiltin(this, name) ? this.ErrPrefix : "")}{name}: {e.Message}");
            return e is UsageException ? 2 : e.ExitCode;
        }
        catch (RegexMatchTimeoutException) when (this.DeadlineNow() >= this._callDeadline - TimeSpan.FromMilliseconds(50))
        {
            throw new OperationCanceledException();  // The match ran into the call's time limit.
        }
        catch (RegexMatchTimeoutException) { throw new LimitExceeded("pattern matching took too long", "regex_timeout"); }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            io.Err.WriteLine($"{name}: invalid number{(s_badNumber.Match(e.Message) is { Success: true } m ? $": '{m.Groups[1].Value}'" : "")}");
            return 1;
        }
        catch (Exception e)
        {
            this.ReportHostError(e);
            io.Err.WriteLine($"{name}: {e.Message}");
            return 1;
        }
    }

    private static readonly Regex s_badNumber = new("input string '(.*)' was not", RegexOptions.Singleline);

    // ---------- script files ----------

    private async Task<int> RunScriptFileAsync(string name, string path, IReadOnlyList<string> argv, Io io, CancellationToken ct)
    {
        if (this.Fs.IsDirectory(path)) { io.Err.WriteLine($"{this.ErrPrefix}{name}: Is a directory"); return 126; }
        if (!this.Fs.IsFile(path)) { var why = this.Fs.WhyMissing(path); io.Err.WriteLine($"{this.ErrPrefix}{name}: {why}"); return why == "Permission denied" ? 126 : 127; }
        if (!this.Fs.CanExecute(path) || !this.Fs.CanRead(path)) { io.Err.WriteLine($"{this.ErrPrefix}{name}: Permission denied"); return 126; }
        var text = this.Fs.ReadAllText(path);
        if (text.StartsWith(ExecutableStub[..4]))
        {
            if (this.StubCommand(path) is { } stub)
            {
                return await this.InvokeAsync([stub, .. argv.Skip(1)], io, ct, skipFunctions: true).ConfigureAwait(false);
            }

            io.Err.WriteLine(this.ErrPrefix + CommandSpec.Format(CommandSpec.Diagnostics.CannotExecuteBinary, ("name", name)));
            return 126;
        }
        if (text.StartsWith("#!"))
        {
            var line = text[2..(text.IndexOf('\n') is var nl and >= 0 ? nl : text.Length)].Trim();
            if (!Regex.IsMatch(line, @"(^|/|\s)(ba)?sh(\s|$)"))
            {
                // The hand-off can lead back to this script (#!/usr/bin/env self), so it counts as a nesting level. No command
                // runs between levels, so ExecCommandAsync's stack check would never see this recursion.
                CheckStack();

                if (++this._state.ScriptDepth > MaxScriptDepth)
                {
                    throw new LimitExceeded($"maximum script nesting level exceeded ({MaxScriptDepth})", "nesting");
                }

                try { return await this.RunInterpreterAsync(name, line, argv, io, ct).ConfigureAwait(false); }
                finally { this._state.ScriptDepth--; }
            }
        }
        return await this.RunScriptTextAsync(text, io, subshell: true, ct, argv.Skip(1).ToList(), new NewProcess(name, name)).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the resolved script that a script file's #! line hands it to, or <see langword="null"/> when the line names a
    /// program or there is no such line.
    /// </summary>
    private string? ScriptInterpreter(string path)
    {
        if (!this.Fs.CanRead(path) || this.StubCommand(path) != null)
        {
            return null;
        }

        var text = this.Fs.ReadAllText(path);
        if (!text.StartsWith("#!"))
        {
            return null;
        }

        var first = text[2..(text.IndexOf('\n') is var nl and >= 0 ? nl : text.Length)].Trim().Split([' ', '\t'], 2)[0];
        return first.Length > 0 && this.ResolvePath(first) is var abs && this.Fs.IsFile(abs) && this.Fs.CanExecute(abs) && this.StubCommand(abs) == null ? abs : null;
    }

    /// <summary>
    /// Runs the program a #! line names, when it is one of the shell's commands. As the kernel does, it passes the line's one
    /// optional argument, then the script and the script's arguments.
    /// </summary>
    private async Task<int> RunInterpreterAsync(string name, string line, IReadOnlyList<string> argv, Io io, CancellationToken ct)
    {
        var parts = line.Split([' ', '\t'], 2);
        var opt = parts.Length > 1 ? parts[1].Trim() : "";
        // An interpreter that is itself a script runs as one. As on Linux, at most four such levels are allowed, since a loop would never end otherwise.
        if (this.StubCommand(parts[0]) == null && this.ResolvePath(parts[0]) is var interp && this.Fs.IsFile(interp) && this.Fs.CanExecute(interp))
        {
            int levels = 0;
            for (var next = interp; next != null && ++levels <= 4;)
            {
                next = this.ScriptInterpreter(next);
            }

            if (levels > 4)
            {
                io.Err.WriteLine("bash: " + CommandSpec.Format(CommandSpec.Diagnostics.BadInterpreter, ("name", name), ("interpreter", parts[0]), ("reason", CommandSpec.Errno.ELOOP)));
                return 126;
            }
            return await this.RunScriptFileAsync(parts[0], interp, [parts[0], .. opt == "" ? [] : new[] { opt }, name, .. argv.Skip(1)], io, ct).ConfigureAwait(false);
        }
        if (this.StubCommand(parts[0]) is not { } program)
        {
            io.Err.WriteLine(this.ErrPrefix + CommandSpec.Format(CommandSpec.Diagnostics.RequiredFileNotFound, ("name", name)));
            return 127;
        }
        List<string> words = opt == "" ? [] : program == "env" && opt.StartsWith("-S") ? [.. opt[2..].Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)] : [opt];
        if (program != "env")
        {
            return await this.InvokeAsync([program, .. words, name, .. argv.Skip(1)], io, ct, skipFunctions: true).ConfigureAwait(false);
        }
        // shortcut: env in a #! line only looks the program up on PATH and does not support env's own options.
        if (words.Count == 0 || !this.IsUnfiled(words[0]) && !this.SearchPathAll(words[0]).Any())
        {
            io.Err.WriteLine($"{parts[0]}: \u2018{(words.Count > 0 ? words[0] : "")}\u2019: No such file or directory");
            if (opt.Contains(' '))
            {
                io.Err.WriteLine($"{parts[0]}: use -[v]S to pass options in shebang lines");
            }

            return 127;
        }
        return await this.InvokeAsync([.. words, name, .. argv.Skip(1)], io, ct, skipFunctions: true).ConfigureAwait(false);
    }

    // ---------- lookup ----------

    /// <summary>
    /// Returns whether <paramref name="name"/> is a registered command with no program file (a shell-only builtin, or an app
    /// command added where there is no /usr/bin), which runs whatever PATH says.
    /// </summary>
    internal bool IsUnfiled(string name) => this._commands.ContainsKey(name) && !name.Contains('/') && !this.Fs.IsFile("/usr/bin/" + name) && !this.Fs.IsFile("/bin/" + name);

    /// <summary>
    /// Returns the registered command a program file stands for, or <see langword="null"/> when <paramref name="path"/> is not
    /// one of the stubs.
    /// </summary>
    internal string? StubCommand(string path)
    {
        var abs = this.ResolvePath(path);
        if (!this.Fs.IsFile(abs) || !this.Fs.CanRead(abs) || this.Fs.ReadAllText(abs) != ExecutableStub)
        {
            return null;
        }

        var name = VirtualFileSystem.GetName(this.Fs.RealPath(abs, out _) ?? abs);
        return this._commands.ContainsKey(name) ? name : null;
    }

    /// <summary>
    /// Lists where PATH would have <paramref name="name"/>, directory by directory, as written. An empty entry is the working
    /// directory, and a leading ~ is expanded as bash does during the search.
    /// </summary>
    /// <remarks>
    /// A PATH that is wholly empty searches the working directory for the bare name, which bash runs as typed and leaves out of
    /// the hash table.
    /// </remarks>
    private IEnumerable<string> PathCandidates(string name) =>
        this.Environment.GetValueOrDefault("PATH", "") == "" ? [name] : this.Environment.GetValueOrDefault("PATH", "").Split(':').Select(d => this.TildePrefix(d) is { } t ? t.Home + d[t.Length..] : d)
            .Select(d => d.Length == 0 ? "./" + name : d.TrimEnd('/') + "/" + name);

    /// <summary>
    /// Searches PATH as bash does. Returns the first executable regular file named <paramref name="name"/> in a directory the
    /// agent can search; failing that, the first such file that isn't executable (running it says "Permission denied");
    /// otherwise <see langword="null"/>.
    /// </summary>
    internal string? SearchPath(string name)
    {
        string? denied = null;
        foreach (var p in this.PathCandidates(name))
        {
            var abs = this.ResolvePath(p);
            if (!this.Fs.IsFile(abs))
            {
                continue;
            }

            if (this.Fs.CanExecute(abs))
            {
                return p;
            }

            denied ??= p;
        }
        return denied;
    }

    /// <summary>
    /// Lists every executable regular file named <paramref name="name"/> on PATH, for <c>type -a</c> and <c>which -a</c>.
    /// </summary>
    internal IEnumerable<string> SearchPathAll(string name) =>
        this.PathCandidates(name).Where(p => this.ResolvePath(p) is var abs && this.Fs.IsFile(abs) && this.Fs.CanExecute(abs));

    /// <summary>
    /// Returns the hash table's entry for <paramref name="name"/> and counts a hit. The table is emptied first if PATH changed.
    /// </summary>
    internal string? HashLookup(string name)
    {
        this.SyncHashed();
        if (!this.Hashed.TryGetValue(name, out var h))
        {
            return null;
        }

        this.Hashed[name] = (h.Path, h.Hits + 1);
        return h.Path;
    }

    internal void SyncHashed()
    {
        var path = this.Environment.GetValueOrDefault("PATH");
        if (path != this._state.HashedFor) { this.Hashed.Clear(); this._state.HashedFor = path; }
    }

    /// <summary>
    /// Finds the program <paramref name="name"/> runs, for <c>type</c> and <c>command -v</c>, from the hash table (counting a
    /// hit) or from PATH. An app command with no program file is reported in /usr/bin, as before.
    /// </summary>
    internal (string Path, bool Hashed)? Locate(string name)
    {
        if (name.Contains('/'))
        {
            return this.ResolvePath(name) is var abs && this.Fs.IsFile(abs) && this.Fs.CanExecute(abs) ? (name, false) : null;
        }

        if (this.HashLookup(name) is { } h)
        {
            return (h, true);
        }

        if (this.SearchPath(name) is { } p)
        {
            return (p.Contains('/') ? p : this.ResolvePath(p), false);
        }

        return this.IsAppOnly(name) ? ("/usr/bin/" + name, false) : null;
    }

    /// <summary>
    /// Lists every program file <paramref name="name"/> could run, in PATH order, for <c>type -a</c> and <c>which</c>.
    /// </summary>
    internal List<string> LocateAll(string name)
    {
        if (name.Contains('/'))
        {
            return this.Locate(name) is { } l ? [l.Path] : [];
        }

        var all = this.SearchPathAll(name).Select(p => p.Contains('/') ? p : this.ResolvePath(p)).ToList();
        if (all.Count == 0 && this.IsAppOnly(name))
        {
            all.Add("/usr/bin/" + name);
        }

        return all;
    }

    /// <summary>
    /// Returns whether <paramref name="name"/> is a command the host registered without a program file (as opposed to a
    /// built-in that lives only in the shell, like hash or time).
    /// </summary>
    internal bool IsAppOnly(string name) =>
        this.IsUnfiled(name) && !(CommandSpec.Commands.TryGetValue(name, out var c) && (c.ShellBuiltin || !c.ProgramFile) && this.IsBuiltin(name));

    // ---------- functions ----------

    private async Task<int> CallFunctionAsync(Command body, IReadOnlyList<string> argv, Io io, CancellationToken ct)
    {
        if (this._state.Locals.Count >= 200)
        {
            throw new LimitExceeded($"{argv[0]}: maximum function nesting level exceeded (200)", "nesting");
        }

        var savedPos = this.Positional;
        var onReturn = this.Traps.GetValueOrDefault("RETURN");
        this.Positional = argv.Skip(1).ToList();
        this._state.Locals.Push([]);
        this._state.LocalArrays.Push(new Dictionary<string, ShellArray?>());
        this._state.FuncNames.Add(argv[0]);
        var where = this._state.FuncWhere.GetValueOrDefault(argv[0], "environment");
        this._state.ErrWhere.Add((where, where != "environment"));
        int code, line = this._state.Lineno;
        try { code = await this.ExecCommandAsync(body, io, ct).ConfigureAwait(false); }
        catch (ReturnSignal r) { code = r.Code; }
        finally
        {
            this._state.ErrWhere.RemoveAt(this._state.ErrWhere.Count - 1);
            this._state.Lineno = line;
            // Shadowed values come back without passing through ChargeVariable, so they are counted again.
            int depth = this._state.Locals.Count;
            foreach (var name in this._state.Locals.Peek().Keys.Concat(this._state.LocalArrays.Peek().Keys))
            {
                this.StageReturns(depth, name);
            }

            foreach (var (k, v) in this._state.LocalArrays.Pop())
            {
                if (v == null) { this.Arrays.Remove(k); } else { this.Arrays[k] = v; this._state.Vars.VariableChars += v.Items.Sum(e => (long)e.Key.Length + e.Value.Length); }
            }

            foreach (var (k, (v, attrs)) in this._state.Locals.Pop())
            {
                if (v == null) { this.Environment.Remove(k); } else { this.Environment[k] = v; this._state.Vars.VariableChars += v.Length; }
                if (attrs == null)
                {
                    this.VarAttrs.Remove(k);
                }
                else
                {
                    this.VarAttrs[k] = attrs;
                }
            }
            this.Positional = savedPos;
            this._state.FuncNames.RemoveAt(this._state.FuncNames.Count - 1);
        }
        // A RETURN trap set inside the function runs as the function returns.
        if (this.Traps.TryGetValue("RETURN", out var trap) && trap != onReturn && trap.Length > 0)
        {
            this.Traps.Remove("RETURN");
            var statusLabel = this.Labels?.Status ?? default;
            await this.RunScriptTextAsync(trap, io, subshell: false, ct).ConfigureAwait(false);
            this.RestoreStatusLabel(statusLabel);
        }
        return this.LastExitCode = code;
    }

    internal bool InFunction => this._state.Locals.Count > 0;

    /// <summary>
    /// Returns whether <paramref name="name"/> is a built-in command, not one the app registered or replaced.
    /// </summary>
    internal bool IsBuiltin(string name) => this._builtinNames?.Contains(name) == true;

    /// <summary>
    /// Formats an argument as bash's <c>set -x</c> traces it, quoted only when it needs to be.
    /// </summary>
    private static string TraceQuote(string s) => s.Length > 0 && s.All(ch => char.IsAsciiLetterOrDigit(ch) || "_./=:,+@%^-".Contains(ch)) ? s : QuoteValue(s);

    /// <summary>
    /// Quotes a value as <c>${x@Q}</c> does: in single quotes, or as <c>$'...'</c> when the text holds control characters.
    /// </summary>
    internal static string QuoteValue(string s) =>
        s.Any(ch => ch < 32 || ch == 127) ? Printf.ShellQuote(s) : "'" + s.Replace("'", "'\\''") + "'";
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation.Language;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.PowerShell;

/// <summary>
/// Runs a PowerShell script that PowerShell's parser has turned into a syntax tree. Only what this class implements
/// exists: files are the machine's (<see cref="Shell.Fs"/>), programs are the machine's commands, and every string,
/// collection and loop is counted against the shell's limits. Nothing of PowerShell's engine runs.
/// </summary>
internal sealed partial class Evaluator
{
    /// <summary>
    /// The deepest that function calls, script blocks and script files may nest.
    /// </summary>
    internal const int MaxDepth = 100;

    private readonly CommandContext _ctx;
    private readonly Shell _shell;
    private readonly CancellationToken _ct;
    private readonly long _maxString;
    private readonly long _budget;
    private readonly Dictionary<string, FunctionDefinitionAst> _functions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _env;
    private readonly Scope _global = new(null);
    private Scope _scope;
    private readonly CallBudget _call;
    private readonly long _stepsStart; // The call's steps when the outermost pwsh began, which its loop limit counts from.

    // What Retain has charged, by identity, so a shared string or array is charged once; weak, so it keeps nothing alive.
    private readonly ConditionalWeakTable<object, object> _retained = new();
    private int _depth;
    private int _tryDepth;
    private bool _ok = true;
    private string _location;
    private TextWriter _err;
    private List<object?>? _errorsToOutput;

    internal Evaluator(CommandContext ctx, long stepsStart)
    {
        this._call = ctx.Budget;
        this._stepsStart = stepsStart;
        this._ctx = ctx;
        this._shell = ctx.Shell;
        this._ct = ctx.CancellationToken;
        this._maxString = ctx.Shell.Options.MaxStringBytes;
        this._budget = SafeMultiply(ctx.Shell.Options.MaxStringBytes, 8);
        this._scope = this._global;
        this._location = ctx.Shell.Cwd;
        this._err = ctx.Stderr;
        this._env = new Dictionary<string, string>(ctx.Shell.Environment, StringComparer.Ordinal);
    }

    // ---------- scripts ----------

    /// <summary>
    /// Parses a script and refuses what the evaluator doesn't implement, before anything runs.
    /// </summary>
    /// <returns>The syntax tree, or <see langword="null"/> after writing the error.</returns>
    internal ScriptBlockAst? Parse(string text, string? path)
    {
        if (ParseTimeHostAccess(text) is { } refused)
        {
            this._ctx.Stderr.WriteLine($"pwsh: {refused}");
            return null;
        }

        ScriptBlockAst ast;
        ParseError[] errors;
        try
        {
            ast = ParseInput(text, path, out errors);
        }
        catch (PsError e)
        {
            this._ctx.Stderr.WriteLine($"{e.Command}: {e.Message}");
            return null;
        }

        if (errors.Length > 0)
        {
            var e = errors[0];
            this._ctx.Stderr.WriteLine($"ParserError: line {e.Extent.StartLineNumber}: {CleanParseMessage(e.Message)}");
            return null;
        }

        if (Check(ast) is { } refusal)
        {
            this._ctx.Stderr.WriteLine($"pwsh: {refusal}");
            return null;
        }

        if (Requirements(ast) is { } unmet)
        {
            this._ctx.Stderr.WriteLine(unmet);
            return null;
        }

        return ast;
    }

    /// <summary>
    /// Finds what PowerShell's parser would resolve against the host while parsing. <c>using module</c> and
    /// <c>configuration</c> make it list the host's module folders, read module files, /etc/passwd and PowerShell's
    /// telemetry id, and set the process's PSModulePath; <c>using assembly</c> can make it open a host DLL. Rather than
    /// model the grammar, this looks at words in the raw text: the word <c>configuration</c> anywhere (unless it is a
    /// variable, parameter or member: after <c>$</c>, <c>-</c>, <c>.</c> or <c>:</c>), and the word <c>using</c> (not
    /// <c>$using</c>) followed anywhere later by <c>module</c>, <c>assembly</c> or <c>namespace</c>. It refuses scripts
    /// that merely mention those words, which errs on the safe side, and it is one linear pass with no pattern to
    /// backtrack.
    /// </summary>
    /// <returns>Why the script is refused, or <see langword="null"/>.</returns>
    internal static string? ParseTimeHostAccess(string text)
    {
        bool sawUsing = false;
        int i = 0;
        while (i < text.Length)
        {
            if (!IsWordChar(text[i]))
            {
                i++;
                continue;
            }

            int start = i;
            while (i < text.Length && IsWordChar(text[i]))
            {
                i++;
            }

            var word = text.AsSpan(start, i - start);
            char before = start > 0 ? text[start - 1] : ' ';
            bool plain = before is not ('$' or '-' or '.' or ':');
            if (plain && word.Equals("configuration", StringComparison.OrdinalIgnoreCase))
            {
                return "'configuration' is not supported: PowerShell's parser resolves it against the host. (The word is refused anywhere in the script.)";
            }

            if (before != '$' && word.Equals("using", StringComparison.OrdinalIgnoreCase))
            {
                sawUsing = true;
            }
            else if (sawUsing && plain && (word.Equals("module", StringComparison.OrdinalIgnoreCase) || word.Equals("assembly", StringComparison.OrdinalIgnoreCase) || word.Equals("namespace", StringComparison.OrdinalIgnoreCase)))
            {
                return "'using module', 'using assembly' and 'using namespace' are not supported: PowerShell's parser resolves them against the host. (The words are refused anywhere in the script.)";
            }
        }

        return null;
    }

    /// <summary>
    /// The PowerShell version a script's <c>#requires -Version</c> is checked against: the language level of the parser
    /// in use (7.4 on .NET 8, 7.6 on .NET 10).
    /// </summary>
    internal static readonly Version LanguageVersion = new(typeof(Parser).Assembly.GetName().Version!.Major, typeof(Parser).Assembly.GetName().Version!.Minor);

    /// <summary>
    /// Checks a script's <c>#requires</c> lines as pwsh does where they can be met here: a version no newer than
    /// <see cref="LanguageVersion"/> and the Core edition. Snap-ins, assemblies, modules, other editions and elevation can't
    /// be met, so the script doesn't run.
    /// </summary>
    /// <returns>Why the script can't run, or <see langword="null"/>.</returns>
    internal static string? Requirements(ScriptBlockAst ast)
    {
        if (ast.ScriptRequirements is not { } r)
        {
            return null;
        }

        if (r.RequiredPSVersion is { } version && version > LanguageVersion)
        {
            return $"ScriptRequiresException: the script requires PowerShell {version}; this is Topwater's PowerShell {LanguageVersion}.";
        }

        if (r.RequiredAssemblies.Count > 0)
        {
            return "ScriptRequiresException: '#requires -Assembly' can't be met: there are no assemblies to load.";
        }

        if (r.RequiredPSEditions.Any(e => !e.Equals("Core", StringComparison.OrdinalIgnoreCase)))
        {
            return "ScriptRequiresException: the script requires a PowerShell edition other than Core.";
        }

        if (r.IsElevationRequired)
        {
            return "ScriptRequiresException: the script requires elevation, which the machine's agent doesn't have.";
        }

        return null;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// Gives a parse error's message without anything about the host: its first line only, and a plain sentence instead
    /// of a .NET exception (whose text can hold stack frames and host paths).
    /// </summary>
    internal static string CleanParseMessage(string message)
    {
        string first = message.Split('\n')[0].Trim();
        return first.Contains("Exception", StringComparison.Ordinal) || first.Contains(" at ", StringComparison.Ordinal) || first.Contains('/') || first.Contains('\\')
            ? "PowerShell's parser could not read this script."
            : first;
    }

    /// <summary>
    /// Calls PowerShell's parser. Plain parsing touches no host file, socket or environment variable (traced with strace);
    /// should a construct that does ever get past <see cref="ParseTimeHostAccess"/>, the process's PSModulePath is put
    /// back as it was.
    /// </summary>
    private static ScriptBlockAst ParseInput(string text, string? path, out ParseError[] errors)
    {
        string? modulePath = Environment.GetEnvironmentVariable("PSModulePath");
        try
        {
            return Parser.ParseInput(text, path, out _, out errors);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The parser's own failure (its exceptions carry host stack traces): the script's error, in plain words.
            throw new PsError("ParserError", "PowerShell's parser could not read this script.") { Terminating = true };
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("PSModulePath") != modulePath)
            {
                Environment.SetEnvironmentVariable("PSModulePath", modulePath);
            }
        }
    }

    /// <summary>
    /// Runs a whole script as <c>pwsh</c> does and returns its exit code.
    /// </summary>
    /// <param name="ast">The script.</param>
    /// <param name="args">The script's arguments.</param>
    /// <param name="path">The script file, or <see langword="null"/> for <c>-Command</c>.</param>
    internal async Task<int> RunAsync(ScriptBlockAst ast, IReadOnlyList<string> args, string? path)
    {
        this._global.Variables["HOME"] = this._env.GetValueOrDefault("HOME", "/");
        this._global.Variables["?"] = true;
        if (path != null)
        {
            this._global.Variables["PSCommandPath"] = path;
            this._global.Variables["PSScriptRoot"] = VirtualFileSystem.GetParent(path);
        }

        try
        {
            var raw = args.Select(ScriptArgument).ToList();
            await this.InvokeBodyAsync(ast, ast.ParamBlock?.Parameters, raw, null, null, newScope: false, display: true).ConfigureAwait(false);
            return path != null || this._ok ? 0 : 1;
        }
        catch (ExitScript e)
        {
            return e.Code;
        }
        catch (PsError e)
        {
            this._ctx.Stderr.WriteLine($"{e.Command}: {e.Message}");
            return 1;
        }
        catch (LoopFlow)
        {
            return this._ok ? 0 : 1; // A break outside a loop ends the script.
        }
    }

    /// <summary>
    /// Reads one argument of <c>pwsh FILE ARG...</c> as pwsh does: <c>-Name</c> and <c>-Name:value</c> are parameters,
    /// anything else a value.
    /// </summary>
    private static RawArg ScriptArgument(string a)
    {
        if (a.Length < 2 || a[0] != '-' || !char.IsLetter(a[1]))
        {
            return new RawArg(null, a, true);
        }

        int colon = a.IndexOf(':');
        return colon > 0 ? new RawArg(a[1..colon], a[(colon + 1)..], true) : new RawArg(a[1..], null, false);
    }

    /// <summary>
    /// Runs a script block's statements: its begin, process and end blocks with its pipeline input.
    /// </summary>
    /// <param name="display">Whether each top-level statement's output is printed as it finishes.</param>
    private async Task InvokeBodyAsync(ScriptBlockAst body, IReadOnlyList<ParameterAst>? parameters, List<RawArg> args, List<object?>? input, List<object?>? output, bool newScope, bool display = false)
    {
        if (++this._depth > MaxDepth)
        {
            this._depth--;
            throw new LimitExceeded($"pwsh: maximum function nesting level exceeded ({MaxDepth})", "nesting");
        }

        var outer = this._scope;
        if (newScope)
        {
            this._scope = new Scope(outer);
        }

        try
        {
            await this.BindParametersAsync(parameters, args).ConfigureAwait(false);
            var sink = output ?? [];
            if (body.BeginBlock is { } begin)
            {
                await this.RunStatementsAsync(begin.Statements, sink, display).ConfigureAwait(false);
            }

            if (body.ProcessBlock is { } process)
            {
                foreach (var item in input ?? [null])
                {
                    this.CountStep();
                    this._scope.Variables["_"] = item;
                    try
                    {
                        await this.RunStatementsAsync(process.Statements, sink, display).ConfigureAwait(false);
                    }
                    catch (ReturnFlow)
                    {
                    }
                }
            }

            if (body.EndBlock is { } end)
            {
                this._scope.Variables["input"] = input?.ToArray() ?? [];
                await this.RunStatementsAsync(end.Statements, sink, display).ConfigureAwait(false);
            }
        }
        catch (ReturnFlow)
        {
        }
        finally
        {
            this._scope = outer;
            this._depth--;
        }
    }

    private async Task BindParametersAsync(IReadOnlyList<ParameterAst>? parameters, List<RawArg> args)
    {
        var rest = new List<object?>();
        var bound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = parameters ?? [];
        string Name(ParameterAst p) => p.Name.VariablePath.UserPath;
        // By name only: resolving the type (ParameterAst.StaticType) would load PowerShell's type table and its dependencies.
        bool IsSwitch(ParameterAst p) => p.Attributes.OfType<TypeConstraintAst>().Any(t => t.TypeName.Name.Equals("switch", StringComparison.OrdinalIgnoreCase) || t.TypeName.Name.EndsWith("SwitchParameter", StringComparison.OrdinalIgnoreCase));

        var positional = new List<object?>();
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Name == null)
            {
                positional.Add(a.Value);
                continue;
            }

            var p = list.FirstOrDefault(p => Name(p).Equals(a.Name, StringComparison.OrdinalIgnoreCase))
                ?? (list.Where(p => Name(p).StartsWith(a.Name, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: 1 } one ? one[0] : null);
            if (p == null)
            {
                rest.Add("-" + a.Name);
                if (a.HasValue)
                {
                    rest.Add(a.Value);
                }

                continue;
            }

            object? value;
            if (IsSwitch(p))
            {
                value = !a.HasValue || ToBool(a.Value);
            }
            else if (a.HasValue)
            {
                value = a.Value;
            }
            else if (i + 1 < args.Count && args[i + 1].Name == null)
            {
                value = args[++i].Value;
            }
            else
            {
                throw new PsError("ParameterBindingException", $"Missing an argument for parameter '{Name(p)}'.");
            }

            this.BindVariable(Name(p), await this.ConstrainAsync(p, value).ConfigureAwait(false));
            bound.Add(Name(p));
        }

        int next = 0;
        foreach (var p in list)
        {
            if (bound.Contains(Name(p)))
            {
                continue;
            }

            if (!IsSwitch(p) && next < positional.Count)
            {
                this.BindVariable(Name(p), await this.ConstrainAsync(p, positional[next++]).ConfigureAwait(false));
            }
            else if (p.DefaultValue != null)
            {
                this.BindVariable(Name(p), await this.ConstrainAsync(p, await this.EvalAsync(p.DefaultValue).ConfigureAwait(false)).ConfigureAwait(false));
            }
            else
            {
                this._scope.Variables[Name(p)] = IsSwitch(p) ? false : null;
            }
        }

        rest.AddRange(positional.Skip(next));
        this.BindVariable("args", rest.ToArray());
    }

    private void BindVariable(string name, object? value)
    {
        this.Retain(value);
        this._scope.Variables[name] = value;
    }

    private Task<object?> ConstrainAsync(ParameterAst p, object? value) =>
        Task.FromResult(p.Attributes.OfType<TypeConstraintAst>().FirstOrDefault() is { } t ? this.Convert(value, t.TypeName.Name) : value);

    // ---------- statements ----------

    private async Task RunStatementsAsync(IEnumerable<StatementAst> statements, List<object?> output, bool display = false)
    {
        foreach (var s in statements)
        {
            var sink = display ? [] : output;
            try
            {
                await this.ExecAsync(s, sink).ConfigureAwait(false);
            }
            catch (PsError e) when (!e.Terminating && this._tryDepth == 0)
            {
                this.Report(e);
            }
            finally
            {
                if (display)
                {
                    this.Flush(sink);
                }
            }
        }
    }

    /// <summary>
    /// Prints what a top-level statement output, as PowerShell's default formatting does.
    /// </summary>
    private void Flush(List<object?> items)
    {
        if (items.Count > 0)
        {
            this._ctx.Stdout.Write(this.FormatText(items));
        }
    }

    private async Task ExecAsync(StatementAst s, List<object?> o)
    {
        this.Tick();
        try
        {
            await this.ExecStatementAsync(s, o).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArithmeticException or InvalidCastException or FormatException or ArgumentException or IndexOutOfRangeException)
        {
            // An overflow or a bad argument in a .NET call is the script's error, which try/catch can handle, as in PowerShell.
            throw new PsError("RuntimeException", e.Message);
        }
    }

    private async Task ExecStatementAsync(StatementAst s, List<object?> o)
    {
        switch (s)
        {
            case PipelineAst p:
                await this.RunPipelineAsync(p, o).ConfigureAwait(false);
                break;
            case CommandExpressionAst c:
                await this.ExpressionStatementAsync(c, o).ConfigureAwait(false);
                break;
            case PipelineChainAst c:
                await this.ExecAsync(c.LhsPipelineChain, o).ConfigureAwait(false);
                if (this._ok == (c.Operator == TokenKind.AndAnd))
                {
                    await this.RunPipelineAsync(c.RhsPipeline, o).ConfigureAwait(false);
                }

                break;
            case AssignmentStatementAst a:
                await this.AssignAsync(a).ConfigureAwait(false);
                break;
            case IfStatementAst i:
                foreach (var (condition, body) in i.Clauses)
                {
                    if (ToBool(await this.ValueOfAsync(condition).ConfigureAwait(false)))
                    {
                        await this.RunStatementsAsync(body.Statements, o).ConfigureAwait(false);
                        return;
                    }
                }

                if (i.ElseClause != null)
                {
                    await this.RunStatementsAsync(i.ElseClause.Statements, o).ConfigureAwait(false);
                }

                break;
            case ForEachStatementAst f:
            {
                var items = this.Enumerate(await this.ValueOfAsync(f.Condition).ConfigureAwait(false)).ToList();
                int n = 0;
                foreach (var item in items)
                {
                    this.CheckIterations(ref n);
                    this.SetVariable(f.Variable.VariablePath, item);
                    if (await this.LoopBodyAsync(f.Body, o).ConfigureAwait(false))
                    {
                        break;
                    }
                }

                break;
            }

            case ForStatementAst f:
            {
                if (f.Initializer != null)
                {
                    await this.ExecAsync(f.Initializer, []).ConfigureAwait(false);
                }

                int n = 0;
                while (f.Condition == null || ToBool(await this.ValueOfAsync(f.Condition).ConfigureAwait(false)))
                {
                    this.CheckIterations(ref n);
                    if (await this.LoopBodyAsync(f.Body, o).ConfigureAwait(false))
                    {
                        break;
                    }

                    if (f.Iterator != null)
                    {
                        await this.ExecAsync(f.Iterator, []).ConfigureAwait(false);
                    }
                }

                break;
            }

            case WhileStatementAst w:
            {
                int n = 0;
                while (ToBool(await this.ValueOfAsync(w.Condition).ConfigureAwait(false)))
                {
                    this.CheckIterations(ref n);
                    if (await this.LoopBodyAsync(w.Body, o).ConfigureAwait(false))
                    {
                        break;
                    }
                }

                break;
            }

            case DoWhileStatementAst d:
            {
                int n = 0;
                do
                {
                    this.CheckIterations(ref n);
                    if (await this.LoopBodyAsync(d.Body, o).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                while (ToBool(await this.ValueOfAsync(d.Condition).ConfigureAwait(false)));
                break;
            }

            case DoUntilStatementAst d:
            {
                int n = 0;
                do
                {
                    this.CheckIterations(ref n);
                    if (await this.LoopBodyAsync(d.Body, o).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                while (!ToBool(await this.ValueOfAsync(d.Condition).ConfigureAwait(false)));
                break;
            }

            case FunctionDefinitionAst fd:
                this._functions[fd.Name] = fd;
                break;
            case ReturnStatementAst r:
                if (r.Pipeline != null)
                {
                    await this.ExecAsync(r.Pipeline, o).ConfigureAwait(false);
                }

                throw new ReturnFlow();
            case ExitStatementAst e:
                throw new ExitScript(e.Pipeline == null ? 0 : (int)ToLong(await this.ValueOfAsync(e.Pipeline).ConfigureAwait(false)));
            case ThrowStatementAst t:
            {
                var value = t.Pipeline == null ? null : await this.ValueOfAsync(t.Pipeline).ConfigureAwait(false);
                if (value is PsObject { Kind: "Error" } record)
                {
                    throw new PsError("Exception", record.Text ?? "", record) { Terminating = true };
                }

                throw new PsError("Exception", value == null ? "ScriptHalted" : this.ToStr(value), value) { Terminating = true };
            }

            case BreakStatementAst:
                throw new LoopFlow(true);
            case ContinueStatementAst:
                throw new LoopFlow(false);
            case TryStatementAst t:
                await this.TryAsync(t, o).ConfigureAwait(false);
                break;
            default:
                throw new PsError("NotSupported", $"{s.GetType().Name} is not supported.") { Terminating = true };
        }
    }

    /// <summary>
    /// Runs a loop's body once.
    /// </summary>
    /// <returns><see langword="true"/> when the body ran <c>break</c>.</returns>
    private async Task<bool> LoopBodyAsync(StatementBlockAst body, List<object?> o)
    {
        try
        {
            await this.RunStatementsAsync(body.Statements, o).ConfigureAwait(false);
            return false;
        }
        catch (LoopFlow f)
        {
            return f.IsBreak;
        }
    }

    private async Task TryAsync(TryStatementAst t, List<object?> o)
    {
        try
        {
            this._tryDepth++;
            try
            {
                await this.RunStatementsAsync(t.Body.Statements, o).ConfigureAwait(false);
            }
            finally
            {
                this._tryDepth--;
            }
        }
        catch (PsError e) when (t.CatchClauses.Count > 0)
        {
            var saved = this._scope.Variables.GetValueOrDefault("_");
            this._scope.Variables["_"] = e.Record();
            try
            {
                await this.RunStatementsAsync(t.CatchClauses[0].Body.Statements, o).ConfigureAwait(false);
            }
            finally
            {
                this._scope.Variables["_"] = saved;
            }
        }
        finally
        {
            if (t.Finally != null)
            {
                await this.RunStatementsAsync(t.Finally.Statements, o).ConfigureAwait(false);
            }
        }
    }

    // ---------- pipelines ----------

    /// <summary>
    /// The arguments of a command before binding: <c>-Name</c> with or without a value, or a positional value.
    /// </summary>
    internal readonly record struct RawArg(string? Name, object? Value, bool HasValue);

    private async Task RunPipelineAsync(PipelineAst p, List<object?> o)
    {
        this._ok = true;
        List<object?>? input = null;
        foreach (var element in p.PipelineElements)
        {
            this.Tick();
            var output = new List<object?>();
            var savedErr = (this._err, this._errorsToOutput);
            string? outFile = null;
            bool append = false, discard = false;
            StringWriter? errFile = null;
            string? errPath = null;
            bool errAppend = false;
            foreach (var r in element.Redirections)
            {
                switch (r)
                {
                    case MergingRedirectionAst m when m.FromStream == RedirectionStream.Error && m.ToStream == RedirectionStream.Output:
                        this._errorsToOutput = output;
                        break;
                    case FileRedirectionAst f:
                    {
                        var target = await this.EvalAsync(f.Location).ConfigureAwait(false);
                        string? path = target == null ? null : this.ToStr(target);
                        if (f.FromStream is RedirectionStream.Output or RedirectionStream.All)
                        {
                            (outFile, append, discard) = (path, f.Append, path == null);
                        }

                        if (f.FromStream is RedirectionStream.Error or RedirectionStream.All)
                        {
                            errFile = new StringWriter();
                            this._err = errFile;
                            (errPath, errAppend) = (path, f.Append);
                        }

                        break;
                    }

                    default:
                        break; // Warning, verbose and other streams: nothing is written to them.
                }
            }

            try
            {
                switch (element)
                {
                    case CommandExpressionAst e:
                        await this.ExpressionStatementAsync(e, output).ConfigureAwait(false);
                        break;
                    case CommandAst c:
                        await this.RunCommandAsync(c, input, output).ConfigureAwait(false);
                        break;
                    default:
                        throw new PsError("NotSupported", $"{element.GetType().Name} is not supported.") { Terminating = true };
                }
            }
            finally
            {
                (this._err, this._errorsToOutput) = savedErr;
                if (errFile != null && errPath != null)
                {
                    this.WriteFile(errPath, errFile.ToString(), errAppend);
                }
            }

            if (outFile != null)
            {
                this.WriteFile(outFile, this.FormatText(output), append);
                output.Clear();
            }
            else if (discard)
            {
                output.Clear();
            }

            input = output;
        }

        foreach (var item in input ?? [])
        {
            this.Emit(o, item);
        }

        this._global.Variables["?"] = this._ok;
    }

    /// <summary>
    /// Outputs an expression's value, item by item. <c>$i++</c> and <c>--$i</c> as a statement output nothing.
    /// </summary>
    private async Task ExpressionStatementAsync(CommandExpressionAst c, List<object?> output)
    {
        var value = await this.EvalAsync(c.Expression).ConfigureAwait(false);
        if (c.Expression is UnaryExpressionAst { TokenKind: TokenKind.PlusPlus or TokenKind.MinusMinus or TokenKind.PostfixPlusPlus or TokenKind.PostfixMinusMinus })
        {
            return;
        }

        foreach (var item in this.Enumerate(value))
        {
            this.Emit(output, item);
        }
    }

    private async Task RunCommandAsync(CommandAst c, List<object?>? input, List<object?> output)
    {
        object? head = c.CommandElements[0] is StringConstantExpressionAst { StringConstantType: StringConstantType.BareWord } bare
            ? bare.Value
            : await this.EvalAsync((ExpressionAst)c.CommandElements[0]).ConfigureAwait(false);
        var args = new List<RawArg>();
        foreach (var element in c.CommandElements.Skip(1))
        {
            switch (element)
            {
                case CommandParameterAst p:
                    args.Add(new RawArg(p.ParameterName, p.Argument == null ? null : await this.EvalAsync(p.Argument).ConfigureAwait(false), p.Argument != null));
                    break;
                case VariableExpressionAst { Splatted: true } v:
                    var splat = this.GetVariable(v.VariablePath);
                    if (splat is PsObject { IsHashtable: true } table)
                    {
                        args.AddRange(table.Pairs.Select(kv => new RawArg(kv.Key, kv.Value, true)));
                    }
                    else
                    {
                        args.AddRange(this.Enumerate(splat).Select(x => new RawArg(null, x, true)));
                    }

                    break;
                case StringConstantExpressionAst { StringConstantType: StringConstantType.BareWord } word:
                    args.Add(new RawArg(null, word.Value, true));
                    break;
                default:
                    args.Add(new RawArg(null, await this.EvalAsync((ExpressionAst)element).ConfigureAwait(false), true));
                    break;
            }
        }

        bool dot = c.InvocationOperator == TokenKind.Dot;
        if (head is ScriptBlockValue block)
        {
            await this.InvokeBodyAsync(block.Ast, block.Ast.ParamBlock?.Parameters, args, input, output, newScope: !dot).ConfigureAwait(false);
            return;
        }

        string name = this.ToStr(head);
        if (this._functions.TryGetValue(name, out var fd))
        {
            await this.InvokeBodyAsync(fd.Body, fd.Parameters ?? fd.Body.ParamBlock?.Parameters, args, input, output, newScope: true).ConfigureAwait(false);
            return;
        }

        if (s_cmdlets.TryGetValue(s_aliases.GetValueOrDefault(name, name), out var cmdlet))
        {
            var bound = this.Bind(cmdlet, args);
            await cmdlet.Run(this, bound, input, output).ConfigureAwait(false);
            return;
        }

        if (name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            await this.RunScriptFileAsync(name, args, input, output, dot).ConfigureAwait(false);
            return;
        }

        if (this.IsProgram(name))
        {
            await this.RunProgramAsync(name, args, input, output).ConfigureAwait(false);
            return;
        }

        throw new PsError(name, $"The term '{name}' is not recognized as a name of a cmdlet, function, script file, or executable program.\nCheck the spelling of the name, or if a path was included, verify that the path is correct and try again.");
    }

    private async Task RunScriptFileAsync(string name, List<RawArg> args, List<object?>? input, List<object?> output, bool dot)
    {
        var path = this.FullPath(name);
        string text;
        try
        {
            text = this._shell.Fs.ReadAllText(path);
        }
        catch (ShellException)
        {
            throw new PsError(name, $"The term '{name}' is not recognized as a name of a cmdlet, function, script file, or executable program.");
        }

        this.CheckLength(text.Length);
        if (ParseTimeHostAccess(text) is { } refused)
        {
            throw new PsError("NotSupported", refused) { Terminating = true };
        }

        var ast = ParseInput(text, path, out ParseError[] errors);
        if (errors.Length > 0)
        {
            throw new PsError("ParserError", $"{path}: line {errors[0].Extent.StartLineNumber}: {CleanParseMessage(errors[0].Message)}") { Terminating = true };
        }

        if (Check(ast) is { } refusal)
        {
            throw new PsError("NotSupported", refusal) { Terminating = true };
        }

        if (Requirements(ast) is { } unmet)
        {
            throw new PsError("ScriptRequiresException", unmet) { Terminating = true };
        }

        await this.InvokeBodyAsync(ast, ast.ParamBlock?.Parameters, args, input, output, newScope: !dot).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns whether <paramref name="name"/> is a program of the machine that pwsh can start: a file path, or a name
    /// on PATH. Bash's own builtins (<c>export</c>, <c>cd</c>) are not programs, as in a real pwsh.
    /// </summary>
    private bool IsProgram(string name)
    {
        if (name.Contains('/'))
        {
            return this._shell.Fs.IsFile(this.FullPath(name));
        }

        return this._shell.SearchPath(name) != null || (this._shell.IsUnfiled(name) && !Topwater.Builtins.IsShellBuiltin(this._shell, name));
    }

    /// <summary>
    /// Runs a program of the machine through the shell, as <c>xargs</c> does: its stdin is the pipeline input as text,
    /// its output comes back as lines, and its exit code goes to <c>$LASTEXITCODE</c>.
    /// </summary>
    private async Task RunProgramAsync(string name, List<RawArg> args, List<object?>? input, List<object?> output)
    {
        var argv = new List<string> { name.Contains('/') ? this.FullPath(name) : name };
        long total = 0;
        void Add(string arg)
        {
            // All the argument texts are held at once until the program ends: bounded together, as bash bounds them.
            total += arg.Length + 1;
            this.CheckLength(total);
            argv.Add(this.Str(arg));
        }

        foreach (var a in args)
        {
            if (a.Name != null)
            {
                Add(a.HasValue ? $"-{a.Name}:{this.ToStr(a.Value)}" : "-" + a.Name);
                continue;
            }

            foreach (var item in this.Enumerate(a.Value))
            {
                Add(this.ToStr(item));
            }
        }

        var stdinText = new StringBuilder();
        foreach (var x in input ?? [])
        {
            stdinText.Append(this.FormatText([x]));
            this.CheckLength(stdinText.Length);
        }

        string stdin = stdinText.ToString();
        var capture = new Shell.CappedWriter(this._shell);
        string cwd = this._shell.Cwd;
        int code;
        try
        {
            if (this._shell.Fs.IsDirectory(this._location))
            {
                this._shell.Cwd = this._location;
            }

            code = await this._shell.InvokeAsync(argv, new Shell.Io(new StdinBuffer(stdin), capture, this._err), this._ct, skipFunctions: true).ConfigureAwait(false);
        }
        finally
        {
            if (this._shell.Fs.IsDirectory(cwd))
            {
                this._shell.Cwd = cwd;
            }
        }

        // What the program printed is now held by this command: it carries the program's label from here on.
        if (this._shell.Labels is { Active: true } labels)
        {
            labels.Current = labels.Current.Join(capture.Label).Join(labels.LastCommand);
        }

        var text = this.Str(capture.ToString());
        if (text.Length > 0)
        {
            this.Charge(2L * text.Length); // The lines are copies of the text.
            foreach (var line in text.TrimEnd('\n').Split('\n'))
            {
                this.Emit(output, line);
            }
        }

        this._global.Variables["LASTEXITCODE"] = code;
        if (code != 0)
        {
            this._ok = false;
        }
    }

    // ---------- errors ----------

    /// <summary>
    /// Writes a non-terminating error, or throws it under <c>-ErrorAction Stop</c> or <c>$ErrorActionPreference = 'Stop'</c>.
    /// </summary>
    internal void WriteError(string source, string message, string? action = null)
    {
        this._ok = false;
        action ??= this._scope.TryGet("ErrorActionPreference", out var pref) && pref != null ? this.ToStr(pref) : "Continue";
        if (action.Equals("Stop", StringComparison.OrdinalIgnoreCase))
        {
            throw new PsError(source, message) { Terminating = true };
        }

        if (action.Equals("SilentlyContinue", StringComparison.OrdinalIgnoreCase) || action.Equals("Ignore", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        this.Report(new PsError(source, message));
    }

    private void Report(PsError e)
    {
        this._ok = false;
        this._global.Variables["?"] = false;
        if (this._errorsToOutput != null)
        {
            this._errorsToOutput.Add(e.Record());
            return;
        }

        this._err.WriteLine($"{e.Command}: {e.Message}");
    }

    // ---------- limits ----------

    /// <summary>
    /// Checks the call's time limit and the stack, before each statement and pipeline stage.
    /// </summary>
    private void Tick()
    {
        this._ct.ThrowIfCancellationRequested();
        CallBudget.CheckStack(static () => new LimitExceeded("pwsh: maximum nesting level exceeded", "nesting"));
    }

    private void CheckIterations(ref int n)
    {
        if (++n > this._shell.Options.MaxLoopIterations)
        {
            throw new LimitExceeded($"pwsh: loop aborted after {this._shell.Options.MaxLoopIterations} iterations (the limit for one loop); process the input with a pipeline or one command instead", "loop_iterations");
        }

        this.CountStep();
    }

    /// <summary>
    /// Counts one step of a loop or of a pipeline's script block against the call's total.
    /// </summary>
    internal void CountStep()
    {
        this._call.Step(this._ct);
        if (this._call.Steps - this._stepsStart > this._shell.Options.MaxLoopIterations * 10L)
        {
            throw new LimitExceeded($"pwsh: loop aborted after {this._shell.Options.MaxLoopIterations * 10L} iterations in this call (the limit for all loops in one call)", "loop_iterations");
        }
    }

    /// <summary>
    /// Charges an allocation to the call's budget (eight times <see cref="ShellOptions.MaxStringBytes"/>), which bounds the
    /// memory one script can hold.
    /// </summary>
    internal void Charge(long bytes)
    {
        // A negative or overflowing amount comes from a size computed wrong: it counts as everything, never as a refund.
        this._call.Made = bytes < 0 || bytes > long.MaxValue - this._call.Made ? long.MaxValue : this._call.Made + bytes;
        if (this._call.Made > this._budget)
        {
            throw new LimitExceeded($"pwsh: the script made more than {this._budget >> 20} MB of strings and collections (the limit for one call); filter earlier or write to a file in pieces", "string_size");
        }
    }

    /// <summary>
    /// Multiplies two sizes that are not negative, giving <see cref="long.MaxValue"/> instead of overflowing.
    /// </summary>
    internal static long SafeMultiply(long a, long b) => a == 0 || b == 0 ? 0 : a > long.MaxValue / b ? long.MaxValue : a * b;

    /// <summary>
    /// Refuses a string longer than <see cref="ShellOptions.MaxStringBytes"/> before it is made.
    /// </summary>
    internal void CheckLength(long length)
    {
        if (length > this._maxString)
        {
            throw Shell.TooLarge("pwsh: string", this._maxString, "filter earlier or write to a file in pieces");
        }
    }

    /// <summary>
    /// Charges a string the script made and returns it.
    /// </summary>
    internal string Str(string s)
    {
        this.CheckLength(s.Length);
        this.Charge(2L * s.Length);
        return this.Charged(s);
    }

    /// <summary>
    /// Notes a string whose characters were already charged where it was made (before it was allocated), so that keeping
    /// it charges nothing more.
    /// </summary>
    internal string Charged(string s)
    {
        if (s.Length >= TrackedLength)
        {
            this._retained.AddOrUpdate(s, s);
        }

        return s;
    }

    /// <summary>
    /// Strings shorter than this are charged each time they are kept rather than tracked by identity: tracking costs more
    /// than they do.
    /// </summary>
    private const int TrackedLength = 256;

    /// <summary>
    /// Charges what a value newly keeps alive, at the moment it becomes reachable after its expression ends: stored in a
    /// variable (also by <c>+=</c>, a parameter, <c>foreach</c>), an array element, a hashtable key or value, an object's
    /// member, or a command's output. Strings count 2 bytes a character, arrays 8 bytes a slot plus 16 for each boxed
    /// value, objects 32 bytes an entry. A string or array already charged (here, or through <see cref="Str"/> where it was
    /// made) counts once, by identity; short strings are charged again each time they are kept, an over-count that is
    /// safe. The budget only grows within a call: nothing is given back when a value is overwritten.
    /// </summary>
    /// <remarks>
    /// This is the budget's backstop: a string made anywhere (a .NET method, a conversion, a cmdlet) can't be kept past the
    /// budget even if the code that made it forgot <see cref="Str"/>. Creation-time checks still bound each string to
    /// <see cref="ShellOptions.MaxStringBytes"/> and stop a large one before it is allocated.
    /// </remarks>
    internal void Retain(object? value, int depth = 0)
    {
        if (depth > MaxValueDepth)
        {
            throw TooDeep();
        }

        switch (value)
        {
            case null or bool:
                return;
            case string s:
                if (s.Length < TrackedLength)
                {
                    this.Charge(2L * s.Length + 32);
                }
                else if (!this._retained.TryGetValue(s, out _))
                {
                    this._retained.AddOrUpdate(s, s);
                    this.Charge(2L * s.Length + 32);
                }

                return;
            case IList<object?> list:
                if (this._retained.TryGetValue(list, out _))
                {
                    return;
                }

                this._retained.AddOrUpdate(list, list);
                this.Charge(8L * list.Count + 32);
                for (int i = 0; i < list.Count; i++)
                {
                    this.WalkStep();
                    var item = list[i];
                    if (item is IList<object?> or PsObject or string)
                    {
                        this.Retain(item, depth + 1);
                    }
                    else if (item != null)
                    {
                        this.Charge(16); // A boxed number, date or char.
                    }
                }

                return;
            case PsObject o:
                if (this._retained.TryGetValue(o, out _))
                {
                    return;
                }

                this._retained.AddOrUpdate(o, o);
                this.Charge(32L * o.Count + 64);
                foreach (var (key, item) in o.Pairs)
                {
                    this.WalkStep();
                    this.Retain(key, depth + 1);
                    this.Retain(item, depth + 1);
                }

                return;
            default:
                return; // A scalar on its own: its box is small and short-lived, and an array that keeps it charges it.
        }
    }

    /// <summary>
    /// Checks the call's cancellation at one step of a walk through values: each element an operator, cmdlet or
    /// conversion visits (through <see cref="Enumerate"/>), and each step of a value's text, members, display or JSON.
    /// One step can be costly (the text of a 4-million-character element), so every step checks; the check is one read.
    /// </summary>
    internal void WalkStep() => this._ct.ThrowIfCancellationRequested();

    internal void Emit(List<object?> output, object? item)
    {
        this.Charge(8);
        this.Retain(item); // Output lives until the pipeline or the variable it goes to lets go.
        output.Add(item);
    }
}

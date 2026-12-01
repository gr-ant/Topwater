// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.PowerShell;

/// <summary>
/// Provides the extension method that gives a shell a <c>pwsh</c> program (<see cref="RegisterPowerShell"/>).
/// </summary>
/// <remarks>
/// <para>
/// <c>pwsh</c> runs PowerShell scripts inside the machine. PowerShell's own parser reads the script; Topwater runs it. Only
/// a subset of the language and cmdlets exists, and it reaches nothing but the machine: files are the shell's file
/// system (with its mounts, labels and limits), and any other command is a program of the machine, run through the shell
/// with its approvals and audit trail. There are no .NET types beyond basic ones, no modules, no <c>Add-Type</c> and no
/// host processes. <c>using</c> statements and <c>configuration</c> are refused before parsing, since PowerShell's
/// parser resolves them against the host. See docs/design/powershell.md.
/// </para>
/// <para>
/// Every string and collection a script makes is counted against eight times <see cref="ShellOptions.MaxStringBytes"/>
/// for the call (nested <c>pwsh</c> calls included), loops against <see cref="ShellOptions.MaxLoopIterations"/>, regular expressions get the shell's match
/// timeout, and the call's time limit and cancellation stop the script between statements.
/// </para>
/// </remarks>
[Experimental("TW016")]
public static class PowerShellExtensions
{
    /// <summary>
    /// The deepest that <c>pwsh</c> calls may nest inside each other (20).
    /// </summary>
    public const int MaxNesting = 20;

    private const string Summary = "run a PowerShell script in this machine (a subset of PowerShell)";

    private const string Usage = """
        Usage: pwsh [-NoProfile] [-NonInteractive] [-Command SCRIPT [ARG...] | -File PATH [ARG...] | PATH [ARG...]]

        Runs a PowerShell script inside this machine. With -Command (or -c) the rest of the line is the script, and
        -Command - reads it from stdin; with -File (or a first argument that names a file) the script is that file and
        the arguments after it go to it. With neither, the script is read from stdin.

        A subset of PowerShell is available: pipelines, variables, functions and param blocks, if/for/foreach/while,
        try/catch, hashtables, [pscustomobject], and the cmdlets Get-ChildItem, Get-Item, Get-Content, Set-Content,
        Add-Content, Out-File, New-Item, Remove-Item, Copy-Item, Move-Item, Test-Path, Get-Location, Set-Location,
        Join-Path, Split-Path, Write-Output, Write-Host, Write-Error, Write-Warning, Where-Object, ForEach-Object,
        Select-Object, Sort-Object, Measure-Object, Group-Object, Select-String, ConvertTo-Json, ConvertFrom-Json,
        Out-String, Out-Null, Format-Table and Format-List. Any other command runs as a program of this machine.
        .NET types beyond basic ones, modules, classes, switch and Add-Type are not available.
        """;

    private static readonly AsyncLocal<int> s_nesting = new();

    // Nested pwsh calls in one tool call share the outer one's loop steps (its memory is the call budget's Made).
    private static readonly AsyncLocal<StrongBox<long>?> s_steps = new();

    /// <summary>
    /// Gives the shell a <c>pwsh</c> program that runs PowerShell scripts inside the machine.
    /// </summary>
    /// <param name="shell">The shell.</param>
    /// <returns>The shell, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shell"/> is <see langword="null"/>.</exception>
    public static Shell RegisterPowerShell(this Shell shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        return shell.Register("pwsh", RunAsync, Summary, Usage);
    }

    private static async Task<int> RunAsync(CommandContext ctx)
    {
        string? script = null, file = null;
        var args = new List<string>();
        for (int i = 0; i < ctx.Args.Count; i++)
        {
            string a = ctx.Args[i];
            if (!a.StartsWith('-') || a == "-")
            {
                file = a;
                args.AddRange(ctx.Args.Skip(i + 1));
                break;
            }

            switch (a.TrimStart('-').ToLowerInvariant())
            {
                case "noprofile" or "nop" or "noninteractive" or "noni" or "nologo" or "nol":
                    continue;
                case "executionpolicy" or "ex" or "ep":
                    i++;
                    continue;
                case "command" or "c":
                    script = string.Join(" ", ctx.Args.Skip(i + 1));
                    script = script == "-" ? ctx.StdinText : script;
                    break;
                case "file" or "f" when i + 1 < ctx.Args.Count:
                    file = ctx.Args[i + 1];
                    args.AddRange(ctx.Args.Skip(i + 2));
                    break;
                default:
                    ctx.Stderr.WriteLine($"The argument '{a}' is not recognized as the name of a script file.");
                    return 64;
            }

            break;
        }

        if (s_nesting.Value >= MaxNesting)
        {
            throw new LimitExceeded($"pwsh: maximum nesting of pwsh calls exceeded ({MaxNesting})", "nesting");
        }

        var steps = s_steps.Value;
        bool outermost = steps == null;
        if (steps == null)
        {
            ctx.Budget.Made = 0; // What an earlier pwsh of the call made is gone with it.
            steps = new StrongBox<long>();
        }

        var evaluator = new Evaluator(ctx, steps);
        string? path = null;
        if (file == "-")
        {
            script = ctx.StdinText;
        }
        else if (file != null)
        {
            path = evaluator.FullPath(file);
            try
            {
                script = ctx.Fs.ReadAllText(path);
            }
            catch (ShellException)
            {
                ctx.Stderr.WriteLine($"The argument '{file}' is not recognized as the name of a script file.");
                return 64;
            }
        }

        script ??= ctx.StdinText;

        // The text and its syntax tree are held while the script runs, so the text counts against the call's limit.
        ctx.Budget.Retain(script.Length, "pwsh: script", "split it into smaller scripts, and keep data in files the script reads");
        try
        {
            if (evaluator.Parse(script, path) is not { } ast)
            {
                return 1;
            }

            s_nesting.Value++;
            s_steps.Value = steps;
            try
            {
                return await evaluator.RunAsync(ast, args, path).ConfigureAwait(false);
            }
            finally
            {
                s_nesting.Value--;
                if (outermost)
                {
                    s_steps.Value = null;
                }
            }
        }
        finally
        {
            ctx.Budget.Release(script.Length);
        }
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI.Tools.Shell;
using Microsoft.Extensions.AI;

namespace Topwater.Agents;

/// <summary>
/// A <see cref="ShellExecutor"/> that runs each command in a Topwater <see cref="Shell"/>: an interpreter in this process with
/// its own file system, so no command starts a process or touches a file on the host.
/// </summary>
/// <remarks>
/// <para>
/// The shell is persistent: the working directory, variables and files carry over from one command to the next, as in the
/// framework's <see cref="ShellMode.Persistent"/> mode. Calls through every executor and <see cref="TopwaterFileStore"/> made
/// over the same shell run one at a time, together with the shell's Topwater.AI function and <see cref="BashTool.ExecuteAsync"/>.
/// </para>
/// <para>
/// The shell's own limits apply (<see cref="ShellOptions.MaxCallDuration"/> and the others). A command that hits one ends
/// with a result, never an exception: a timeout is exit code 124 with <see cref="Microsoft.Agents.AI.Tools.Shell.ShellResult.TimedOut"/>
/// set, and the note that says which limit stopped the call ends <see cref="Microsoft.Agents.AI.Tools.Shell.ShellResult.Stderr"/>.
/// Only cancelling the token passed to <see cref="RunAsync"/> throws.
/// </para>
/// <para>
/// The executor does not own the shell: disposing it leaves the shell as it is.
/// </para>
/// </remarks>
[Experimental("TW003")]
public sealed class TopwaterShellExecutor : ShellExecutor
{
    /// <summary>
    /// The default for the most characters of standard output a result keeps (30,000).
    /// </summary>
    public const int DefaultMaxOutputLength = 30_000;

    private readonly Shell _shell;
    private readonly int _maxOutputLength;

    /// <summary>
    /// Initializes a new instance of the <see cref="TopwaterShellExecutor"/> class.
    /// </summary>
    /// <param name="shell">The shell that runs the commands.</param>
    /// <param name="maxOutputLength">
    /// The most characters of standard output a result keeps; standard error keeps a sixth of it. The rest is cut and the
    /// result is marked <see cref="Microsoft.Agents.AI.Tools.Shell.ShellResult.Truncated"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="shell"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxOutputLength"/> is less than 6.</exception>
    public TopwaterShellExecutor(Shell shell, int maxOutputLength = DefaultMaxOutputLength)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOutputLength, 6);

        this._shell = shell;
        this._maxOutputLength = maxOutputLength;
    }

    /// <summary>
    /// Gets the shell that runs the commands.
    /// </summary>
    public Shell Shell => this._shell;

    /// <inheritdoc />
    public override async Task<Microsoft.Agents.AI.Tools.Shell.ShellResult> RunAsync(string command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        return await this._shell.RunGatedAsync(() => this.RunInGateAsync(command, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<Microsoft.Agents.AI.Tools.Shell.ShellResult> RunInGateAsync(string command, CancellationToken cancellationToken)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        Topwater.ShellResult result = await this._shell.RunAsync(command, cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();

        // With output overflow on, a stream the shell saved to a file is cut with the shell's note, which names the file.
        bool truncated = Clip(result.Stdout, this._maxOutputLength, result.OverflowNotes.Stdout, out string stdout);
        truncated |= Clip(result.Stderr, this._maxOutputLength / 6, result.OverflowNotes.Stderr, out string stderr);

        // The limit note is appended after the cut, so it is never lost.
        if (result.Trailer is not null)
        {
            stderr += (stderr.Length == 0 || stderr.EndsWith('\n') ? string.Empty : "\n") + result.Trailer;
        }

        return new Microsoft.Agents.AI.Tools.Shell.ShellResult(
            stdout,
            stderr,
            result.ExitCode,
            stopwatch.Elapsed,
            truncated,
            TimedOut: result.ExitCode == 124 && result.Trailer is not null);
    }

    /// <summary>
    /// Builds the framework's shell tool over this executor: one string parameter, <c>command</c>, and the result as
    /// <see cref="Microsoft.Agents.AI.Tools.Shell.ShellResult.FormatForModel"/> gives it.
    /// </summary>
    /// <param name="name">The function name the model sees.</param>
    /// <param name="description">The function description the model sees; by default <see cref="BashTool.DescriptionFor"/>.</param>
    /// <param name="requireApproval">
    /// When <see langword="true"/> (the default), wraps the function in <see cref="ApprovalRequiredAIFunction"/>. Nothing the
    /// command does reaches the host, so a host that approves every call anyway can pass <see langword="false"/>.
    /// </param>
    /// <returns>An <see cref="AIFunction"/> that runs the model's command through <see cref="RunAsync"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    public override AIFunction AsAIFunction(string name = "run_shell", string? description = null, bool requireApproval = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        AIFunction function = AIFunctionFactory.Create(
            async ([Description("The bash command to run.")] string command, CancellationToken cancellationToken) =>
                (await this.RunAsync(command, cancellationToken).ConfigureAwait(false)).FormatForModel(),
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = description ?? BashTool.DescriptionFor(this._shell),
            });

        return requireApproval ? new ApprovalRequiredAIFunction(function) : function;
    }

    /// <inheritdoc />
    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static bool Clip(string text, int maxLength, string? note, out string clipped)
    {
        if (text.Length <= maxLength)
        {
            clipped = text;
            return false;
        }

        clipped = text[..maxLength] + "\n... [" + (note ?? $"output truncated, {text.Length - maxLength} more characters") + "]\n";
        return true;
    }
}

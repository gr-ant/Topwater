// Copyright (c) Grant Miller. Licensed under the MIT License.

// python3: CPython compiled to WebAssembly, run over this machine's files (Wasi.cs). Opt-in: the command exists only after
// the host calls RegisterPython. See docs/python.md.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Python;

/// <summary>
/// Represents the options of the <c>python3</c> command that <see cref="PythonShellExtensions.RegisterPython"/> adds.
/// </summary>
[Experimental("TW018")]
public sealed class PythonOptions
{
    /// <summary>
    /// Gets the most bytes of WebAssembly memory one call may use, from 64 MB to 4 GB. The interpreter starts at about 40 MB;
    /// a program past the limit gets <c>MemoryError</c>. The default is 256 MB.
    /// </summary>
    public long MaxMemory { get; init; } = 256L << 20;

    /// <summary>
    /// Gets a folder of yours where the compiled interpreter is kept between processes, so only the first process pays the
    /// compile, or <see langword="null"/> (the default) to compile once per process.
    /// </summary>
    /// <remarks>
    /// The folder holds machine code: trust it as you trust your own program files. A file there is used only when it
    /// carries an HMAC under the folder's secret (<c>cache.key</c>, 0600) and, on Linux and macOS, the folder and the files
    /// belong to the process's user and nobody else may write them. Windows doesn't check the folder's access list: use a
    /// folder only your user can reach.
    /// </remarks>
    public string? CacheDirectory { get; init; }
}

/// <summary>
/// Represents a failure to load the interpreter: its files are missing or altered, or Wasmtime can't run on this platform.
/// </summary>
[Experimental("TW018")]
public sealed class PythonUnavailableException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PythonUnavailableException"/> class.
    /// </summary>
    /// <param name="message">Why the interpreter can't run.</param>
    public PythonUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PythonUnavailableException"/> class.
    /// </summary>
    /// <param name="message">Why the interpreter can't run.</param>
    /// <param name="innerException">The failure that caused it.</param>
    public PythonUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Provides <see cref="RegisterPython"/>, which gives a shell the <c>python3</c> command.
/// </summary>
[Experimental("TW018")]
public static class PythonShellExtensions
{
    /// <summary>
    /// The name of the command.
    /// </summary>
    public const string CommandName = "python3";

    /// <summary>
    /// Gives the agent <c>python3</c>: CPython 3.14 compiled to WebAssembly, run in this process over the machine's files and
    /// nothing else (docs/python.md).
    /// </summary>
    /// <remarks>
    /// The program reads and writes the machine's files as the agent's user, under the shell's limits, labels, approvals and
    /// audit trail like any command. It reaches no host file, socket or process. The first call in a process compiles the
    /// interpreter (seconds; see <see cref="PythonOptions.CacheDirectory"/>), here rather than in front of the agent. A fork
    /// of the shell keeps the command.
    /// </remarks>
    /// <param name="shell">The shell to add the command to.</param>
    /// <param name="options">The memory limit and compile cache, or <see langword="null"/> for the defaults.</param>
    /// <returns>The shell, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="PythonOptions.MaxMemory"/> is below 64 MB or above 4 GB.</exception>
    /// <exception cref="PythonUnavailableException">The interpreter can't be loaded.</exception>
    public static Shell RegisterPython(this Shell shell, PythonOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        options ??= new PythonOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxMemory, 64L << 20);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.MaxMemory, 4L << 30); // a wasm32 memory holds at most 4 GB
        Wasi.GetRuntime(options.CacheDirectory); // fails here, in the host's code, when the interpreter can't run
        var spec = CommandSpec.Of(CommandName);
        return shell.Register(CommandName, ctx => RunAsync(ctx, options), spec.Summary, spec.Help);
    }

    private static string Message(string key, params (string Name, string Value)[] values) => CommandSpec.Message(CommandName, key, values);

    /// <summary>
    /// Runs <paramref name="fn"/> on a new thread with a stack large enough for the guest.
    /// </summary>
    private static Task<T> InThreadAsync<T>(Func<T> fn)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(fn());
            }
            catch (Exception e)
            {
                done.SetException(e); // handed to the awaiting command, which throws it there
            }
        }, Wasi.ThreadStack)
        { IsBackground = true, Name = "topwater-python3" };
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// Joins consecutive writes to one stream, so a multi-byte character split across writes decodes whole.
    /// </summary>
    private static IEnumerable<(int Fd, byte[] Data)> Runs(List<(int Fd, byte[] Data)> output)
    {
        int fd = 0;
        var chunk = new MemoryStream();
        foreach (var (w, data) in output)
        {
            if (w != fd && chunk.Length > 0)
            {
                yield return (fd, chunk.ToArray());
                chunk.SetLength(0);
            }

            fd = w;
            chunk.Write(data);
        }

        if (chunk.Length > 0)
        {
            yield return (fd, chunk.ToArray());
        }
    }

    private static TimeSpan Clamp(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : t;

    private static async Task<int> RunAsync(CommandContext ctx, PythonOptions options)
    {
        var sh = ctx.Shell;
        var spec = CommandSpec.Of(CommandName);
        var args = ctx.Args;
        if (args.Count > 0 && args[0] is "-h" or "-?" or "--help" or "--help-all")
        {
            ctx.Stdout.Write(spec.Help);
            return 0;
        }

        if (args.Count > 0 && args[0] is "-V" or "--version")
        {
            ctx.Stdout.WriteLine(spec.Version);
            return 0;
        }

        Wasi.Runtime rt;
        try
        {
            rt = Wasi.GetRuntime(options.CacheDirectory);
        }
        catch (PythonUnavailableException e)
        {
            ctx.Stderr.WriteLine($"{CommandName}: " + Message("unavailable", ("reason", e.Message)));
            return 1;
        }

        // The guest sees the exported variables and PWD, nothing of the host's environment.
        var env = sh.Environment.Where(e => e.Key != "PWD" && sh.IsExported(e.Key)).OrderBy(e => e.Key, StringComparer.Ordinal)
            .Append(new("PWD", sh.Cwd)).ToList();
        var deadline = DateTime.UtcNow + Clamp(sh.Options.MaxCallDuration);
        if (sh.CallDeadline < deadline)
        {
            deadline = sh.CallDeadline;
        }

        var mounts = sh.MountTable;

        // A mounted file or folder the program reached before it was fetched: fetch it now (the guest waits on its thread),
        // unlike other commands, which say "run the command again".
        bool Fetch()
        {
            if (!mounts.Items.Any(m => m.HasMisses))
            {
                return false;
            }

            // Waits for the fetch to finish, so nothing changes the files under the guest once it goes on: the token (`timeout`,
            // the caller) and the deadline end the source calls, and with them the fetch.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
            stop.CancelAfter(Clamp(deadline - DateTime.UtcNow));
            try
            {
                mounts.AfterAsync(stop.Token).Wait(CancellationToken.None);
            }
            catch (AggregateException)
            {
                // a failure is kept for the retry to report; a cancellation ends the guest at its next check
            }

            return true;
        }

        var stdin = ByteText.Encode(ctx.StdinText);
        var guest = new Wasi.Guest(sh.Fs, [CommandName, .. args], env, stdin, sh.Options.MaxStringBytes, options.MaxMemory, rt.Stdlib, deadline,
            ctx.CancellationToken, mounts.Items.Count > 0 ? Fetch : null);
        Wasi.Outcome outcome;
        try
        {
            outcome = await InThreadAsync(() => Wasi.Run(rt, guest)).ConfigureAwait(false);
        }
        catch (Wasi.OutputFullException)
        {
            throw sh.TooLarge("output", "write to a file in smaller pieces or filter earlier in the pipeline");
        }

        foreach (var (fd, data) in Runs(guest.Output)) // in the order written, so 2>&1 interleaves them as a real process's
        {
            (fd == 1 ? ctx.Stdout : ctx.Stderr).Write(ByteText.Decode(data));
        }

        foreach (var note in guest.Notes.Distinct())
        {
            ctx.Stderr.WriteLine($"{CommandName}: " + note); // a file a mount had not fetched yet
        }

        foreach (var (path, errno) in guest.WriteBackErrors)
        {
            ctx.Stderr.WriteLine($"{CommandName}: " + Message("writeBack", ("file", path), ("errno", Wasi.ErrnoText(errno))));
        }

        // Past the call's (or `timeout`'s) limit, whatever the program saw: ends it as for any command.
        ctx.CancellationToken.ThrowIfCancellationRequested();
        sh.CheckDeadline();
        if (outcome.TimedOut)
        {
            ctx.Stderr.WriteLine($"{CommandName}: " + Message("stopped"));
            return 1;
        }

        if (outcome.StackOverflow)
        {
            ctx.Stderr.WriteLine($"{CommandName}: " + Message("stackOverflow"));
            return 1;
        }

        if (outcome.Aborted)
        {
            ctx.Stderr.WriteLine($"{CommandName}: " + Message("aborted"));
            return 134;
        }

        if (outcome.Trap is { } trap)
        {
            ctx.Stderr.WriteLine($"{CommandName}: " + Message("fatal", ("reason", trap)));
            return 1;
        }

        int code = outcome.Code & 0xFF;
        return code != 0 ? code : guest.WriteBackErrors.Count > 0 ? 1 : 0;
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Cli;

/// <summary>
/// Where a subcommand reads and writes. <see cref="Terminal"/> is <see langword="false"/> when standard input is a pipe or a file.
/// </summary>
internal sealed record Io(TextReader In, TextWriter Out, TextWriter Err, bool Terminal);

/// <summary>
/// A subcommand. <see cref="Run"/> is <see langword="null"/> for one that exists only in other builds.
/// </summary>
internal sealed record Command(string Usage, string Summary, Func<string[], Io, CancellationToken, Task<int>>? Run, string? Unavailable = null);

internal static class Program
{
    private static Task<int> Main(string[] args) =>
        Cli.RunAsync(args, new Io(Console.In, Console.Out, Console.Error, !Console.IsInputRedirected && !Console.IsOutputRedirected), CancellationToken.None);
}

internal static class Cli
{
    /// <summary>
    /// Every subcommand. A build with more features adds its entries here; the ones with a null handler are listed in
    /// <c>topwater --help</c> and answer with their "not available" message until then.
    /// </summary>
    internal static readonly Dictionary<string, Command> Commands = new(StringComparer.Ordinal)
    {
        ["shell"] = new("shell [options]", "an interactive shell on the simulated machine (the default)", (a, io, ct) => ShellCommandAsync(a, io, ct)),
        ["run"] = new("run [options] \"<command>\"", "run one command, print its output, exit with its exit code", RunCommandAsync),
        ["mcp"] = new("mcp [options]", "serve the machine over stdio as an MCP server with one `bash` tool", McpCommandAsync),
        ["snapshot"] = new("snapshot save|load|info FILE [options]", "write the machine to FILE, open a shell on FILE, or describe FILE", SnapshotCommandAsync),
        ["export"] = new("export FILE [options]", "write the machine (and its history, if it has one) to FILE as a .topwater file", ExportCommand),
        ["import"] = new("import FILE --state STATE", "check FILE and make its machine the --state file", ImportCommandAsync),
        ["replay"] = new("replay FILE [options]", "re-run a recorded session and report every call that prints something else", ReplayCommandAsync),
        ["mount"] = new("mount [--session NAME] HOST:PATH | --url | ...", "add a folder, file, site, program or MCP server to a running session", ControlChannel.MountCommandAsync),
        ["unmount"] = new("unmount [--session NAME] PATH|NAME|SITE", "take away something `mount` added", (a, io, ct) => ControlChannel.OtherCommandAsync("unmount", a, io, ct)),
        ["mounts"] = new("mounts [--session NAME]", "list what `mount` added to a running session", (a, io, ct) => ControlChannel.OtherCommandAsync("mounts", a, io, ct)),
        ["changes"] = new("changes [--session NAME] PATH [--apply|--discard]", "show, apply or discard the agent's changes in a staged mount", (a, io, ct) => ControlChannel.OtherCommandAsync("changes", a, io, ct)),
    };

    private const string OptionsHelp = """
        Options (every subcommand):
          --state FILE        load the machine from FILE if it exists; save it there after every command and on exit
          --from FILE         start from the snapshot FILE when there is no --state file yet (FILE is never written)
          --import HOST:PATH  copy the host file or directory HOST into the machine at PATH when it starts (a copy, never live)
          --export PATH:HOST  copy PATH out of the machine to the host path HOST when it exits
          --timeout SECONDS   time limit for one command (default 120)
          --disk MB           size of the simulated disk (default 128)
          --session NAME      shell and mcp: let `topwater mount --session NAME` add to this machine while it runs
          --allow-mount DIR   shell and mcp: `topwater mount` may only copy or mount host paths inside DIR (repeatable)

        Without --import, --export or `topwater mount` nothing on this computer is read or written, except the --state and
        --from files. `topwater mount --help` explains adding to a running session.
        """;

    public static string Usage()
    {
        var lines = Commands.Select(c => $"  topwater {c.Value.Usage,-42} {c.Value.Summary}{(c.Value.Run == null ? " (not available in this build)" : "")}");
        return $"Topwater {McpServerCommand.Version}: a simulated Linux shell for agents. Nothing typed into it reaches this computer.\n\n" +
               $"Usage:\n{string.Join('\n', lines)}\n\n{OptionsHelp}\n";
    }

    public static async Task<int> RunAsync(string[] args, Io io, CancellationToken ct)
    {
        try
        {
            if (args is ["-h" or "--help" or "help", ..]) { io.Out.Write(Usage()); return 0; }
            if (args is ["--version"]) { io.Out.WriteLine(McpServerCommand.Version); return 0; }
            var (command, rest) = args.Length > 0 && Commands.TryGetValue(args[0], out var c) ? (c, args[1..]) : (Commands["shell"], args);
            if (command.Run == null)
            {
                io.Err.WriteLine($"topwater {args[0]}: not available in this build ({command.Unavailable})");
                return 1;
            }
            return await command.Run(rest, io, ct);
        }
        catch (CliException e)
        {
            io.Err.WriteLine($"topwater: {e.Message}");
            return 2;
        }
    }

    /// <summary>
    /// Reads the shared options. Options may come anywhere, except that with <paramref name="stopAtCommand"/> the first word that
    /// is not an option starts the command, so <c>topwater run ls -la</c> passes <c>-la</c> to ls.
    /// </summary>
    /// <param name="args">The subcommand's arguments.</param>
    /// <param name="stopAtCommand">Whether the first word that is not an option starts a command.</param>
    /// <returns>The options, the remaining words, and whether help was asked for.</returns>
    /// <exception cref="CliException">An option is unknown or has a missing or invalid value.</exception>
    /// <param name="serving">Whether the subcommand serves a machine (<c>shell</c>, <c>mcp</c>), where --session applies.</param>
    internal static (MachineOptions Options, List<string> Words, bool Help) Parse(string[] args, bool stopAtCommand = false, bool serving = false)
    {
        var o = new MachineOptions();
        var rest = new List<string>();
        var help = false;
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (rest.Count > 0 && stopAtCommand || a == "--") { rest.AddRange(args[(a == "--" ? i + 1 : i)..]); break; }
            string Value() => i + 1 < args.Length ? args[++i] : throw new CliException($"{a} needs a value");
            switch (a)
            {
                case "-h" or "--help": help = true; break;
                case "--state": o.State = Value(); break;
                case "--from": o.From = Value(); break;
                case "--import":
                {
                    var v = Value();
                    var at = v.LastIndexOf(':');   // The host side may be C:\..., but the machine path has no colon.
                    if (at <= 0 || at == v.Length - 1)
                    {
                        throw new CliException($"--import {v}: expected HOST:PATH, e.g. ./proj:/home/agent/proj");
                    }

                    o.Imports.Add((v[..at], v[(at + 1)..]));
                    break;
                }
                case "--export":
                {
                    var v = Value();
                    var at = v.IndexOf(':');
                    if (at <= 0 || at == v.Length - 1)
                    {
                        throw new CliException($"--export {v}: expected PATH:HOST, e.g. /home/agent/proj:./out");
                    }

                    o.Exports.Add((v[..at], v[(at + 1)..]));
                    break;
                }
                case "--timeout":
                    o.TimeoutSeconds = double.TryParse(Value(), NumberStyles.Float, CultureInfo.InvariantCulture, out var t) && t > 0 ? t : throw new CliException("--timeout takes a number of seconds");
                    break;
                case "--disk":
                    o.DiskMegabytes = long.TryParse(Value(), out var d) && d is > 0 and < 1L << 40 ? d : throw new CliException("--disk takes a number of megabytes");
                    break;
                case "--session" or "--allow-mount" when !serving:
                    throw new CliException($"{a} applies only to topwater shell and topwater mcp");
                case "--session":
                    o.Session = ControlChannel.CheckName(Value());
                    break;
                case "--allow-mount":
                    o.AllowMount.Add(Value());
                    break;
                default:
                    if (a.StartsWith('-') && a.Length > 1 && rest.Count == 0 || a.StartsWith("--"))
                    {
                        throw new CliException($"unknown option {a} (see topwater --help)");
                    }

                    rest.Add(a);
                    break;
            }
        }
        return (o, rest, help);
    }

    private static string Prompt(Shell shell)
    {
        var home = shell.Environment.GetValueOrDefault("HOME", "/home/" + shell.Options.User);
        var cwd = shell.Cwd;
        if (cwd == home || cwd.StartsWith(home + "/"))
        {
            cwd = "~" + cwd[home.Length..];
        }

        return $"{shell.Options.User}@{shell.Options.Hostname}:{cwd}$ ";
    }

    private static readonly Regex s_exitLine = new(@"^\s*exit(\s+(?<code>\d+))?\s*;?\s*$");

    private static async Task<int> ShellCommandAsync(string[] args, Io io, CancellationToken ct, MachineOptions? preset = null)
    {
        var (o, rest, help) = preset is null ? Parse(args, serving: true) : (preset, [], false);
        if (help) { io.Out.Write(Usage()); return 0; }
        if (rest.Count > 0)
        {
            throw new CliException($"unknown command {rest[0]} (see topwater --help)");
        }

        var machine = Machine.Open(o, io.Err);
        var shell = machine.Shell;
        await using var control = o.Session is null ? null : ControlServer.Start(o, machine, io.Err);

        // Piped input is a script: run it whole, so multi-line constructs work, and pass its exit code through.
        if (!io.Terminal)
        {
            var script = await io.In.ReadToEndAsync(ct);
            return await RunAndPrintAsync(machine, script, io, ct, control);
        }

        io.Err.WriteLine($"Topwater {McpServerCommand.Version}: a simulated machine; nothing you type reaches this computer. `help` lists the programs, `exit` or Ctrl+D quits." +
            (o.Session is null ? "" : $" Add files to it from another terminal with: topwater mount --session {o.Session} HOST:PATH"));
        var editor = new LineEditor([.. shell.History]);
        var exitCode = 0;
        while (editor.ReadLine(Prompt(shell)) is { } line)
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }
            // shortcut: Only a bare `exit [n]` ends the session (inside a compound command it ends that command); detect ExitSignal if that matters.
            if (s_exitLine.Match(line) is { Success: true } exit) { exitCode = exit.Groups["code"].Success ? int.Parse(exit.Groups["code"].Value) & 255 : 0; break; }

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ConsoleCancelEventHandler onCtrlC = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += onCtrlC;
            string output;
            // Print the same text the model gets and the web shell shows: stdout, stderr, [exit code N] and a limit's trailer.
            try { output = await BashTool.ExecuteAsync(shell, line, cancel.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { output = "^C\n"; }
            finally { Console.CancelKeyPress -= onCtrlC; }
            // What the user mounted meanwhile; the agent of an MCP session gets the same lines.
            var notes = machine.TakeNotes();
            if (notes.Length > 0)
            {
                io.Err.Write(notes);
            }

            if (output != "(no output)")
            {
                io.Out.Write(output.EndsWith('\n') ? output : output + "\n");
            }

            await machine.SaveGatedAsync(ct);
        }
        if (control != null)
        {
            await control.DisposeAsync();   // No mount may change the machine after its last save.
        }

        if (!machine.Close() && exitCode == 0)
        {
            exitCode = 1; // A save or an export failed.
        }

        return exitCode;
    }

    private static async Task<int> RunAndPrintAsync(Machine machine, string command, Io io, CancellationToken ct, ControlServer? control = null)
    {
        var result = await machine.Shell.RunAsync(command, ct);
        if (control != null)
        {
            await control.DisposeAsync();
        }

        io.Out.Write(result.Stdout);
        io.Err.Write(result.Stderr);
        if (result.Trailer != null)
        {
            io.Err.WriteLine(result.Trailer);
        }

        if (!machine.Close() && result.ExitCode == 0)
        {
            return 1; // A save or an export failed.
        }

        return result.ExitCode;
    }

    private static async Task<int> RunCommandAsync(string[] args, Io io, CancellationToken ct)
    {
        var (o, rest, help) = Parse(args, stopAtCommand: true);
        if (help) { io.Out.Write(Usage()); return 0; }
        if (rest.Count == 0)
        {
            throw new CliException("run: missing the command, e.g. topwater run \"ls -la\"");
        }

        return await RunAndPrintAsync(Machine.Open(o, io.Err), string.Join(' ', rest), io, ct);
    }

    private static async Task<int> McpCommandAsync(string[] args, Io io, CancellationToken ct)
    {
        var (o, rest, help) = Parse(args, serving: true);
        if (help) { io.Out.Write(Usage()); return 0; }
        if (rest.Count > 0)
        {
            throw new CliException($"mcp: unexpected argument {rest[0]}");
        }

        var machine = Machine.Open(o, io.Err);
        await using var control = o.Session is null ? null : ControlServer.Start(o, machine, io.Err);
        // Standard output carries the protocol, so everything for people goes to standard error (MCP clients show it in their logs).
        io.Err.WriteLine($"topwater mcp {McpServerCommand.Version}: serving one simulated machine over stdio. " +
            (o.Imports.Count + o.Exports.Count == 0 ? "No host files are copied in or out" : $"{o.Imports.Count} import(s), {o.Exports.Count} export(s) on exit") +
            (o.State != null ? $"; the machine is saved to {o.State}." : "; the machine is discarded on exit.") +
            (control is null ? "" : $" Add to it with: topwater mount --session {o.Session} HOST:PATH"));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A client stopping the server sends SIGTERM (or closes stdin); either way the state is saved and the exports run.
        using var onTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
        using var onInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
        var ok = true;
        try
        {
            await using var server = McpServerCommand.Create(machine, Console.OpenStandardInput(), new BufferedStream(Console.OpenStandardOutput()));
            await server.RunAsync(stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (control != null)
            {
                await control.DisposeAsync();   // No mount may change the machine after its last save.
            }

            ok = machine.Close();
        }
        return ok ? 0 : 1;   // 1 means a state file or an export could not be written.
    }

    private static async Task<int> SnapshotCommandAsync(string[] args, Io io, CancellationToken ct)
    {
        var (o, rest, help) = Parse(args);
        if (help) { io.Out.Write(Usage()); return 0; }
        if (rest is not [var verb, var file])
        {
            throw new CliException("snapshot: expected save|load|info FILE");
        }

        switch (verb)
        {
            case "save":
            {
                var machine = Machine.Open(o, io.Err, saves: false);
                Machine.SaveTo(machine.Shell, file);
                io.Out.WriteLine($"saved {file}");
                return 0;
            }
            case "load":
                if (!File.Exists(file))
                {
                    throw new CliException($"snapshot load: {file}: no such file");
                }

                o.From = file;
                o.State = null;   // Loading only looks at the file and never changes it.
                return await ShellCommandAsync([], io, ct, o);
            case "info":
                io.Out.Write(Describe(file, o.ToShellOptions()));
                return 0;
            default:
                throw new CliException($"snapshot: unknown action {verb} (save, load or info)");
        }
    }

    /// <summary>
    /// Loads a .topwater file, a snapshot or an older JSON Lines recording as a recording, turning load errors into
    /// <see cref="CliException"/>.
    /// </summary>
    private static Recording LoadRecording(string file, ShellOptions limits)
    {
        try { return Recording.Load(file, limits); }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new CliException(e is FileNotFoundException ? $"{file}: no such file" : $"{file}: {e.Message}");
        }
    }

    /// <summary>
    /// Gets the machine a file holds: a .topwater file's manifest, or for an older JSON Lines recording, the machine after its
    /// last call.
    /// </summary>
    private static async Task<ShellSnapshot> MachineOfAsync(string file, ShellOptions limits, CancellationToken ct)
    {
        var recording = LoadRecording(file, limits);
        if (recording.Calls.Count == 0)
        {
            return recording.Start;
        }

        if (recording.Calls[^1].SnapshotAfter is { } end)
        {
            return end;
        }

        return (await recording.ShellAtAsync(recording.Calls.Count - 1, cancellationToken: ct)).Snapshot();
    }

    private static void Write(string path, Action<Stream> save)
    {
        var temp = path + ".tmp";
        try
        {
            using (var file = File.Create(temp))
            {
                save(file);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CliException($"{path}: {e.Message}"); }
        catch (InvalidDataException e) // A recording's checkpoint is read when it is first used, which is here.
        {
            File.Delete(temp);
            throw new CliException(e.Message);
        }
    }

    private static Task<int> ExportCommand(string[] args, Io io, CancellationToken ct)
    {
        var (o, rest, help) = Parse(args);
        if (help) { io.Out.Write(Usage()); return Task.FromResult(0); }
        if (rest is not [var file])
        {
            throw new CliException("export: expected one FILE, e.g. topwater export --state machine.topwater copy.topwater");
        }
        // A source with history keeps it, which also turns an older .jsonl recording into a .topwater file.
        var source = o.State is { } s && File.Exists(s) ? s : o.From;
        if (source != null && LoadRecording(source, o.ToShellOptions()) is { Calls.Count: > 0 } recording)
        {
            if (o.Imports.Count + o.Exports.Count > 0)
            {
                throw new CliException($"export: {source} has history, which is written as it is; --import and --export don't apply");
            }

            Write(file, recording.Save);
            io.Out.WriteLine($"exported {file} ({recording.Calls.Count} calls)");
            return Task.FromResult(0);
        }
        var machine = Machine.Open(o, io.Err, saves: false);
        Write(file, machine.Shell.Save);
        io.Out.WriteLine($"exported {file}");
        return Task.FromResult(0);
    }

    private static async Task<int> ImportCommandAsync(string[] args, Io io, CancellationToken ct)
    {
        var (o, rest, help) = Parse(args);
        if (help) { io.Out.Write(Usage()); return 0; }
        if (rest is not [var file])
        {
            throw new CliException("import: expected one FILE, e.g. topwater import run.topwater --state machine.topwater");
        }

        if (o.State is not { } state)
        {
            throw new CliException("import: --state STATE is required: the file to write the machine to");
        }

        if (o.From != null || o.Imports.Count + o.Exports.Count > 0)
        {
            throw new CliException("import: only --state, --timeout and --disk apply");
        }

        Machine.RefuseHistory(state, o.ToShellOptions());
        var snapshot = await MachineOfAsync(file, o.ToShellOptions(), ct);
        Write(state, snapshot.Save);
        io.Out.WriteLine($"imported {file} into {state}");
        return 0;
    }

    private static async Task<int> ReplayCommandAsync(string[] args, Io io, CancellationToken ct)
    {
        var (o, rest, help) = Parse(args);
        if (help) { io.Out.Write(Usage()); return 0; }
        if (rest is not [var file])
        {
            throw new CliException("replay: expected one FILE, e.g. topwater replay run.topwater");
        }

        if (o.State != null || o.From != null || o.Imports.Count + o.Exports.Count > 0)
        {
            throw new CliException("replay: only --timeout and --disk apply");
        }

        var recording = LoadRecording(file, o.ToShellOptions());
        if (recording.Calls.Count == 0)
        {
            throw new CliException($"replay: {file} holds a machine but no recorded calls");
        }
        // A deterministic run must match exactly; any other differs in times and random names, which are normalised away.
        var report = await recording.ReplayAsync(new ReplayOptions { Normalize = recording.IsDeterministic ? null : ReplayNormalizers.Volatile }, cancellationToken: ct);
        io.Out.Write(report.ToString());
        return report.Matches ? 0 : 1;
    }

    /// <summary>
    /// Checks the file the way <see cref="ShellSnapshot.Load(Stream, ShellOptions)"/> does, then summarises its manifest.
    /// </summary>
    internal static string Describe(string file, ShellOptions limits)
    {
        try
        {
            using var stream = File.OpenRead(file);
            ShellSnapshot.Load(stream, limits);
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            using var manifest = zip.GetEntry("manifest.json")!.Open();
            var m = JsonDocument.Parse(manifest).RootElement;
            int Count(string name) => m.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array ? p.GetArrayLength() : 0;
            var history = zip.GetEntry("history.jsonl") != null ? LoadRecording(file, limits) : null;
            var files = m.GetProperty("files").EnumerateArray().ToList();
            var regular = files.Where(f => f.GetProperty("type").GetString() == "file").ToList();
            long bytes = regular.Sum(f => f.TryGetProperty("size", out var s) ? s.GetInt64() : 0);
            return $"""
                {file}: topwater-snapshot version {m.GetProperty("version").GetInt32()}
                  created   {m.GetProperty("created").GetString()}
                  machine   {m.GetProperty("user").GetString()}@{m.GetProperty("hostname").GetString()}, cwd {m.GetProperty("cwd").GetString()}
                  files     {regular.Count} files, {files.Count - regular.Count} directories, {bytes} bytes
                  session   {Count("variables")} variables, {Count("functions")} functions, {Count("history")} history entries

                """ + (history == null ? "" : $"  history   {history.Calls.Count} calls, {1 + history.Calls.Count(c => c.SnapshotAfter != null)} checkpoints\n");
        }
        // The summary reads fields that Load does not require (a snapshot without "files" loads as an empty machine).
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException
            or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new CliException(e is FileNotFoundException ? $"{file}: no such file" : e is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException ? e.Message : $"{file}: {e.Message}");
        }
    }
}

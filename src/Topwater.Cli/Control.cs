// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using Topwater.Mcp;

namespace Topwater.Cli;

/// <summary>
/// A request from <c>topwater mount</c>, <c>unmount</c>, <c>mounts</c> or <c>changes</c> to a running session. Host paths in
/// it are already absolute.
/// </summary>
internal sealed class ControlRequest
{
    /// <summary>Gets what to do: <c>mount</c>, <c>unmount</c>, <c>list</c> or <c>changes</c>.</summary>
    public string Op { get; init; } = "";
    /// <summary>Gets what is mounted: <c>path</c>, <c>url</c>, <c>program</c> or <c>mcp</c>.</summary>
    public string Kind { get; init; } = "path";
    /// <summary>Gets the host path, URL or host program.</summary>
    public string? Host { get; init; }
    /// <summary>Gets the machine path, or the name the agent calls a program by.</summary>
    public string? Path { get; init; }
    /// <summary>Gets <c>copy</c>, <c>read-only</c>, <c>staged</c> or <c>live</c>; for <c>changes</c>, <c>apply</c> or <c>discard</c>.</summary>
    public string? Mode { get; init; }
    /// <summary>Gets the label of what is mounted, or <see langword="null"/> for the kind's default.</summary>
    public string? Label { get; init; }
    /// <summary>Gets a value indicating whether a sandboxed program may use the network.</summary>
    public bool Network { get; init; }
    /// <summary>Gets a value indicating whether a program runs without bubblewrap.</summary>
    public bool Unsandboxed { get; init; }
    /// <summary>Gets a value indicating whether an MCP server's tools that may change things are mounted too.</summary>
    public bool TrustTools { get; init; }
    /// <summary>Gets the command line that starts an MCP server.</summary>
    public List<string> Args { get; init; } = [];
}

/// <summary>
/// The answer to a <see cref="ControlRequest"/>.
/// </summary>
internal sealed record ControlResponse(bool Ok, string Text);

/// <summary>
/// Finds sessions and sends them requests: the client side of <c>topwater mount</c> and its siblings.
/// </summary>
/// <remarks>
/// A session is a Unix domain socket in a directory only its user can open (<see cref="RunDirectory"/>), so the agent,
/// which has no host access at all, and other users of the computer can't reach it.
/// </remarks>
internal static class ControlChannel
{
    /// <summary>
    /// Gets or sets the directory used instead of <see cref="RunDirectory"/>, for tests.
    /// </summary>
    internal static string? DirectoryOverride { get; set; }

    private static readonly Regex s_name = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$");

    internal const int MaxMessageBytes = 1 << 20;

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>
    /// Gets the directory that holds the sessions' sockets: <c>$XDG_RUNTIME_DIR/topwater</c>, else <c>~/.topwater/run</c>
    /// (<c>%LOCALAPPDATA%\topwater\run</c> on Windows).
    /// </summary>
    public static string RunDirectory()
    {
        if (DirectoryOverride is { } dir)
        {
            return dir;
        }

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "topwater", "run");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return !string.IsNullOrEmpty(xdg) && Path.IsPathRooted(xdg) && Directory.Exists(xdg)
            ? Path.Combine(xdg, "topwater")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".topwater", "run");
    }

    /// <summary>
    /// Creates <see cref="RunDirectory"/> for its user alone, or checks that an existing one is a real directory that no
    /// other user can open.
    /// </summary>
    /// <exception cref="CliException">The directory is a link or other users can open it.</exception>
    public static string PrivateDirectory()
    {
        var dir = RunDirectory();
        if (OperatingSystem.IsWindows())
        {
            // shortcut: on Windows the folder relies on the profile's ACL (only its user); set an explicit ACL if that ever isn't enough.
            Directory.CreateDirectory(dir);
            return dir;
        }

        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir, OwnerOnly);
            File.SetUnixFileMode(dir, OwnerOnly);
        }

        var info = new DirectoryInfo(dir);
        if (info.LinkTarget != null)
        {
            throw new CliException($"--session: {dir} is a symbolic link; the sessions need a real directory that only you can open");
        }

        if ((info.UnixFileMode & Others) != 0)
        {
            throw new CliException($"--session: other users can open {dir}; make it yours alone with: chmod 700 {dir}");
        }

        return dir;
    }

    /// <summary>
    /// Checks a session name: letters, digits, dot, dash and underscore, at most 64.
    /// </summary>
    public static string CheckName(string name) =>
        s_name.IsMatch(name) ? name : throw new CliException($"--session {name}: a name is letters, digits, '.', '-' and '_' (at most 64)");

    /// <summary>
    /// Gets the socket of the named session, or of the only running one when <paramref name="name"/> is <see langword="null"/>.
    /// </summary>
    /// <exception cref="CliException">There is no such session, or several and none was named.</exception>
    public static string Find(string? name)
    {
        var dir = RunDirectory();
        if (name != null)
        {
            var path = Path.Combine(dir, CheckName(name) + ".sock");
            return File.Exists(path) ? path : throw new CliException($"no session {name} is running (start one with: topwater mcp --session {name})");
        }

        var all = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.sock").Order(StringComparer.Ordinal).ToList() : [];
        return all switch
        {
            [var one] => one,
            [] => throw new CliException("no session is running; start one with --session NAME (topwater mcp --session NAME, or topwater --session NAME)"),
            _ => throw new CliException($"several sessions are running ({string.Join(", ", all.Select(Path.GetFileNameWithoutExtension))}); pick one with --session NAME"),
        };
    }

    /// <summary>
    /// Sends one request and returns the session's answer.
    /// </summary>
    /// <exception cref="CliException">The session can't be reached.</exception>
    public static async Task<ControlResponse> SendAsync(string socketPath, ControlRequest request, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
        }
        catch (SocketException e)
        {
            throw new CliException($"session {Path.GetFileNameWithoutExtension(socketPath)} is not running ({e.Message})");
        }

        await using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"), cancellationToken);
        var line = await ReadLineAsync(stream, cancellationToken) ?? throw new CliException("the session closed the connection without an answer");
        return JsonSerializer.Deserialize<ControlResponse>(line) ?? throw new CliException("the session's answer was empty");
    }

    /// <summary>
    /// Reads one line of at most <see cref="MaxMessageBytes"/>, or <see langword="null"/> when the stream ends first.
    /// </summary>
    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            int n = await stream.ReadAsync(chunk, cancellationToken);
            if (n == 0)
            {
                return null;
            }

            int end = Array.IndexOf(chunk, (byte)'\n', 0, n);
            buffer.Write(chunk, 0, end >= 0 ? end : n);
            if (buffer.Length > MaxMessageBytes)
            {
                throw new InvalidDataException("the message is too long");
            }

            if (end >= 0)
            {
                return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            }
        }
    }

    // ---------- the subcommands ----------

    private const string MountHelp = """
        Add to a running session's machine (one started with --session NAME). Only you can do this: the agent can't.
          topwater mount [--session NAME] HOST:PATH [--copy|--read-only|--staged|--live] [--label LABEL]
          topwater mount [--session NAME] --url URL PATH [--label LABEL]      download a copy to PATH
          topwater mount [--session NAME] --url URL --live                    let curl and wget GET from that site
          topwater mount [--session NAME] --program NAME[=PROGRAM] [--network] [--unsandboxed]
          topwater mount [--session NAME] --mcp NAME [--network] [--unsandboxed] [--trust-tools] -- COMMAND [ARGS...]
          topwater unmount [--session NAME] PATH|NAME|SITE
          topwater mounts [--session NAME]
          topwater changes [--session NAME] PATH [--apply|--discard]

        A folder is mounted read-only by default; --copy copies it in, --staged keeps the agent's changes for you to apply
        with `topwater changes`, and --live writes them to your folder. Programs and MCP servers run under bubblewrap
        unless you pass --unsandboxed. LABEL is public, private, untrusted or untrusted-private.

        """;

    /// <summary>
    /// Runs <c>topwater mount</c>.
    /// </summary>
    public static async Task<int> MountCommandAsync(string[] args, Io io, CancellationToken ct)
    {
        string? session = null, label = null, mode = null, kind = null, name = null, url = null;
        bool network = false, unsandboxed = false, trust = false;
        var words = new List<string>();
        var command = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Value() => i + 1 < args.Length ? args[++i] : throw new CliException($"mount: {a} needs a value");
            switch (a)
            {
                case "-h" or "--help": io.Out.Write(MountHelp); return 0;
                case "--session": session = Value(); break;
                case "--label": label = Value(); break;
                case "--copy" or "--read-only" or "--staged" or "--live": mode = mode == null ? a[2..] : throw new CliException("mount: give one of --copy, --read-only, --staged and --live"); break;
                case "--url": kind = "url"; url = Value(); break;
                case "--program": kind = "program"; name = Value(); break;
                case "--mcp": kind = "mcp"; name = Value(); break;
                case "--network": network = true; break;
                case "--unsandboxed": unsandboxed = true; break;
                case "--trust-tools": trust = true; break;
                case "--": command.AddRange(args[(i + 1)..]); i = args.Length; break;
                default:
                    if (a.StartsWith('-'))
                    {
                        throw new CliException($"mount: unknown option {a} (see topwater mount --help)");
                    }

                    words.Add(a);
                    break;
            }
        }

        ControlRequest request;
        switch (kind)
        {
            case null:
            {
                if (words is not [var spec] || spec.LastIndexOf(':') is var at && (at <= 0 || at == spec.Length - 1))
                {
                    throw new CliException("mount: expected HOST:PATH, e.g. topwater mount ./proj:/mnt/proj (see topwater mount --help)");
                }

                request = new() { Op = "mount", Kind = "path", Host = Path.GetFullPath(spec[..at]), Path = spec[(at + 1)..], Mode = mode ?? "read-only", Label = label };
                break;
            }
            case "url":
                if (mode is not (null or "copy" or "live") || mode == "live" ? words.Count != 0 : words.Count != 1)
                {
                    throw new CliException("mount: expected --url URL PATH (a copy) or --url URL --live");
                }

                request = new() { Op = "mount", Kind = "url", Host = url, Path = words.FirstOrDefault(), Mode = mode ?? "copy", Label = label };
                break;
            case "program":
            {
                if (words.Count > 0 || mode != null || label != null)
                {
                    throw new CliException("mount: expected --program NAME[=PROGRAM] [--network] [--unsandboxed]");
                }

                var eq = name!.IndexOf('=');
                var (program, host) = eq < 0 ? (name, name) : (name[..eq], name[(eq + 1)..]);
                request = new() { Op = "mount", Kind = "program", Path = program, Host = HostProgram(host), Network = network, Unsandboxed = unsandboxed };
                break;
            }
            default:
                if (words.Count > 0 || mode != null || label != null || command.Count == 0)
                {
                    throw new CliException("mount: expected --mcp NAME [--network] [--unsandboxed] [--trust-tools] -- COMMAND [ARGS...]");
                }

                command[0] = HostProgram(command[0]);
                request = new() { Op = "mount", Kind = "mcp", Path = name, Args = command, Network = network, Unsandboxed = unsandboxed, TrustTools = trust };
                break;
        }

        return await SendAndPrintAsync(session, request, io, ct);
    }

    /// <summary>
    /// Finds a host program the way your shell would: a path as it is, else on your PATH.
    /// </summary>
    private static string HostProgram(string program) =>
        program.Contains('/') || program.Contains('\\') ? Path.GetFullPath(program)
            : HostCommand.FindOnPath(program) ?? throw new CliException($"mount: {program}: not found on your PATH");

    /// <summary>
    /// Runs <c>topwater unmount</c>, <c>topwater mounts</c> and <c>topwater changes</c>.
    /// </summary>
    public static async Task<int> OtherCommandAsync(string op, string[] args, Io io, CancellationToken ct)
    {
        string? session = null, mode = null;
        var words = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "-h" or "--help": io.Out.Write(MountHelp); return 0;
                case "--session": session = i + 1 < args.Length ? args[++i] : throw new CliException("--session needs a value"); break;
                case "--apply" or "--discard" when op == "changes": mode = a[2..]; break;
                default:
                    if (a.StartsWith('-'))
                    {
                        throw new CliException($"{op}: unknown option {a} (see topwater mount --help)");
                    }

                    words.Add(a);
                    break;
            }
        }

        if (op == "mounts" ? words.Count != 0 : words.Count != 1)
        {
            throw new CliException(op switch
            {
                "unmount" => "unmount: expected one PATH, program NAME or SITE, as `topwater mounts` lists it",
                "changes" => "changes: expected one PATH, a staged or live mount",
                _ => "mounts: takes no arguments but --session",
            });
        }

        var request = new ControlRequest { Op = op == "mounts" ? "list" : op, Path = words.FirstOrDefault(), Mode = mode };
        return await SendAndPrintAsync(session, request, io, ct);
    }

    private static async Task<int> SendAndPrintAsync(string? session, ControlRequest request, Io io, CancellationToken ct)
    {
        var response = await SendAsync(Find(session), request, ct);
        (response.Ok ? io.Out : io.Err).Write(response.Ok ? response.Text : $"topwater {(request.Op == "list" ? "mounts" : request.Op)}: {response.Text}");
        if (!response.Text.EndsWith('\n'))
        {
            (response.Ok ? io.Out : io.Err).WriteLine();
        }

        return response.Ok ? 0 : 1;
    }
}

/// <summary>
/// Listens on a session's socket and carries out what the user asks: the server side of <c>topwater mount</c>.
/// </summary>
/// <remarks>
/// Requests are handled one at a time, each under the shell's call lock, so a mount waits for the agent's running command
/// and the next command sees it. The agent is told at the start of its next output (<see cref="Machine.Note"/>).
/// </remarks>
internal sealed class ControlServer : IAsyncDisposable
{
    private readonly Socket _listener;
    private readonly string _path;
    private readonly Machine _machine;
    private readonly TextWriter _log;
    private readonly List<string> _allow;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly Dictionary<string, Added> _added = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (bool Http, DataLabel Label)> _web = new(StringComparer.Ordinal);

    /// <summary>
    /// The time a client has to send its request.
    /// </summary>
    internal static TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Something the user added: its kind, a line about it for <c>topwater mounts</c>, and how to take it away again.
    /// </summary>
    private sealed record Added(string Kind, string What, Func<Task<string>> Remove);

    private ControlServer(Socket listener, string path, Machine machine, List<string> allow, TextWriter log)
    {
        this._listener = listener;
        this._path = path;
        this._machine = machine;
        this._allow = allow;
        this._log = log;
        this._loop = Task.Run(this.AcceptAsync);
    }

    /// <summary>
    /// Gets the socket's path.
    /// </summary>
    public string SocketPath => this._path;

    /// <summary>
    /// Starts listening as session <see cref="MachineOptions.Session"/>.
    /// </summary>
    /// <exception cref="CliException">The name is bad, the session is already running, or the directory isn't private.</exception>
    public static ControlServer Start(MachineOptions options, Machine machine, TextWriter log)
    {
        var name = ControlChannel.CheckName(options.Session!);
        var allow = new List<string>();
        foreach (var dir in options.AllowMount)
        {
            var real = RealPath(dir);
            allow.Add(Directory.Exists(real) ? real : throw new CliException($"--allow-mount {dir}: no such directory"));
        }

        var path = Path.Combine(ControlChannel.PrivateDirectory(), name + ".sock");
        if (File.Exists(path))
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                probe.Connect(new UnixDomainSocketEndPoint(path));
                throw new CliException($"--session {name}: a session of that name is already running");
            }
            catch (SocketException)
            {
                File.Delete(path);   // Left behind by a session that was killed.
            }
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            listener.Listen(8);
        }
        catch (Exception e) when (e is SocketException or ArgumentException or IOException)
        {
            listener.Dispose();
            throw new CliException($"--session {name}: cannot listen on {path}: {e.Message}");
        }

        return new ControlServer(listener, path, machine, allow, log);
    }

    /// <summary>
    /// Stops listening, removes the socket, and takes away the programs and MCP servers the user added (their processes and
    /// folders); mounts and copies stay in the machine.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        this._stop.Cancel();
        this._listener.Dispose();
        try
        {
            await this._loop;
        }
        catch (OperationCanceledException)
        {
        }

        File.Delete(this._path);
        foreach (var added in this._added.Values.Where(a => a.Kind is "program" or "mcp"))
        {
            try
            {
                await added.Remove();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                this._log.WriteLine($"topwater: {e.Message}");
            }
        }
    }

    private async Task AcceptAsync()
    {
        while (!this._stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await this._listener.AcceptAsync(this._stop.Token);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }

            try
            {
                await this.HandleAsync(client);
            }
            catch (Exception e) when (e is IOException or SocketException or JsonException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                this._log.WriteLine($"topwater: control request failed: {e.Message}");
            }
            finally
            {
                client.Dispose();
            }
        }
    }

    private async Task HandleAsync(Socket client)
    {
        await using var stream = new NetworkStream(client, ownsSocket: false);
        ControlResponse response;
        if (OperatingSystem.IsLinux() && PeerUid(client) is { } uid && uid != GetEffectiveUserId())
        {
            response = new(false, "this session belongs to another user");
        }
        else
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(this._stop.Token);
            read.CancelAfter(ReadTimeout);
            var line = await ControlChannel.ReadLineAsync(stream, read.Token);
            var request = line == null ? null : JsonSerializer.Deserialize<ControlRequest>(line);
            if (request == null)
            {
                return;
            }

            try
            {
                response = new(true, await this.RunAsync(request, this._stop.Token));
            }
            catch (Exception e) when (e is CliException or ShellException or IOException or InvalidOperationException or ArgumentException
                or UnauthorizedAccessException or HttpRequestException or MountSourceException or TaskCanceledException)
            {
                response = new(false, e is TaskCanceledException && !this._stop.IsCancellationRequested ? "timed out" : e.Message);
            }
        }

        await stream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response) + "\n"), this._stop.Token);
    }

    /// <summary>
    /// Gets the user id of the process on the other end (Linux, <c>SO_PEERCRED</c>), or <see langword="null"/>.
    /// </summary>
    private static uint? PeerUid(Socket socket)
    {
        var credentials = new byte[12];   // struct ucred: pid, uid, gid
        try
        {
            return socket.GetRawSocketOption(1, 17, credentials) == 12 ? BitConverter.ToUInt32(credentials, 4) : null;   // SOL_SOCKET, SO_PEERCRED
        }
        catch (SocketException)
        {
            return null;
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    // ---------- requests ----------

    /// <summary>
    /// Carries out one request under the shell's call lock and returns the text for the user.
    /// </summary>
    internal Task<string> RunAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        var shell = this._machine.Shell;
        if (request.Op == "list")
        {
            return shell.RunGatedAsync(() => Task.FromResult(this.List()), cancellationToken);
        }

        var action = $"{request.Op} {request.Kind} {request.Host} {request.Path} {request.Mode} {string.Join(' ', request.Args)}".TrimEnd();
        return shell.RunAuditedAsync("host_mount", action, async () =>
        {
            var text = request.Op switch
            {
                "mount" => await this.MountAsync(request, cancellationToken),
                "unmount" => await this.UnmountAsync(request.Path ?? ""),
                "changes" => await this.ChangesAsync(request, cancellationToken),
                _ => throw new CliException($"unknown request {request.Op}"),
            };
            this._machine.Save();
            return text;
        }, cancellationToken);
    }

    private string List()
    {
        if (this._added.Count == 0)
        {
            return "nothing added in this session\n";
        }

        var sb = new StringBuilder();
        foreach (var (key, added) in this._added)
        {
            int pending = added.Kind == "folder" ? this._machine.Shell.PendingChanges(key).Count : 0;
            sb.Append(CultureInvariant($"{key}\t{added.What}{(pending > 0 ? $" ({pending} pending changes)" : "")}\n"));
        }

        return sb.ToString();
    }

    private static string CultureInvariant(FormattableString s) => FormattableString.Invariant(s);

    private Task<string> MountAsync(ControlRequest r, CancellationToken ct) => r.Kind switch
    {
        "path" => this.MountPathAsync(r, ct),
        "url" => this.MountUrlAsync(r, ct),
        "program" => Task.FromResult(this.MountProgram(r)),
        "mcp" => this.MountMcpAsync(r, ct),
        _ => throw new CliException($"mount: unknown kind {r.Kind}"),
    };

    private async Task<string> MountPathAsync(ControlRequest r, CancellationToken ct)
    {
        var shell = this._machine.Shell;
        var host = this.AllowedHost(r.Host ?? "");
        var path = this.Target(r.Path ?? "");
        var label = Label(r.Label, default);
        bool folder = Directory.Exists(host);
        if (r.Mode == "copy")
        {
            Machine.Import(shell, host, path, label, "mount");
            this._added[path] = new("copy", $"a copy of {host}", () => this.Delete(path));
            this._machine.Note($"[the user copied a {(folder ? "folder" : "file")} from their computer to {path}; it is yours to change]");
            return $"copied {host} to {path}\n";
        }

        var mode = r.Mode switch
        {
            "read-only" => MountMode.ReadOnly,
            "staged" => MountMode.Staged,
            "live" => MountMode.Live,
            _ => throw new CliException($"mount: unknown mode {r.Mode}"),
        };
        if (!folder)
        {
            throw new CliException($"{host}: only a folder can be mounted; copy a single file with --copy");
        }

        // The id is saved in snapshots and shown by the agent's `mount`, so it is the folder's name, never its host path.
        var id = Path.GetFileName(host.TrimEnd(Path.DirectorySeparatorChar));
        for (int n = 2; shell.Mounts.Any(m => m.Type == "local-folder" && m.Id == id); n++)
        {
            id = $"{Path.GetFileName(host.TrimEnd(Path.DirectorySeparatorChar))}-{n}";
        }

        await shell.MountAsync(path, new LocalFolderSource(host, writable: mode != MountMode.ReadOnly, id), new MountOptions { Mode = mode, Label = label }, ct);
        var modeName = r.Mode;
        this._added[path] = new("folder", $"{host}, {modeName}", () => Task.FromResult(this.Unmount(path)));
        this._machine.Note(mode switch
        {
            MountMode.ReadOnly => $"[the user mounted a folder from their computer at {path}, read-only]",
            MountMode.Staged => $"[the user mounted a folder from their computer at {path}; your changes there wait for the user to review them]",
            _ => $"[the user mounted a folder from their computer at {path}; your changes there are written to the user's computer]",
        });
        return $"mounted {host} at {path} ({modeName})\n";
    }

    private string Unmount(string path)
    {
        var shell = this._machine.Shell;
        if (shell.PendingChanges(path).Count is var n and > 0)
        {
            throw new CliException($"{path} has {n} pending changes; apply or discard them first: topwater changes {path} --apply (or --discard)");
        }

        shell.Unmount(path);
        return $"[the user unmounted {path}]";
    }

    private Task<string> Delete(string path)
    {
        var fs = this._machine.Shell.Fs;
        if (fs.Exists(path, follow: false))
        {
            fs.Delete(path, recursive: true);
        }

        return Task.FromResult($"[the user removed {path}]");
    }

    private async Task<string> MountUrlAsync(ControlRequest r, CancellationToken ct)
    {
        var shell = this._machine.Shell;
        if (!Uri.TryCreate(r.Host, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
        {
            throw new CliException($"{r.Host}: expected an http or https URL without a user name or password");
        }

        if (r.Mode == "live")
        {
            var site = uri.IsDefaultPort ? uri.IdnHost.ToLowerInvariant() : $"{uri.IdnHost.ToLowerInvariant()}:{uri.Port}";
            this.Free(site);
            this._web[site] = (uri.Scheme == "http", Label(r.Label, DataLabel.Untrusted));
            this.ApplyWeb();
            this._added[site] = new("web", "curl and wget may GET from this site", () =>
            {
                this._web.Remove(site);
                this.ApplyWeb();
                return Task.FromResult($"[the user took away curl and wget access to {site}]");
            });
            this._machine.Note($"[the user let curl and wget reach {site} (GET only)]");
            return $"curl and wget in the machine may now GET from {site}\n";
        }

        var fs = shell.Fs;
        var path = this.Target(r.Path ?? "");
        if ((r.Path ?? "").EndsWith('/') || fs.IsDirectory(path))
        {
            var name = Uri.UnescapeDataString(uri.Segments[^1]).Trim('/');
            path = VirtualFileSystem.Normalize(path, name is "" or "." or ".." || name.Contains('/') || name.Contains('\0') || name.Length > 255 ? "download" : name);
            path = this.Target(path);
        }

        this.Free(path);
        long free = fs.Capacity - fs.UsedBytes;
        // shortcut: the download holds the agent's next call for up to a minute; download before taking the lock if that hurts.
        using var http = new HttpClient(new SocketsHttpHandler { MaxAutomaticRedirections = 10 }) { Timeout = TimeSpan.FromSeconds(60) };
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new CliException($"{uri}: HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        var data = new MemoryStream();
        await using (var body = await response.Content.ReadAsStreamAsync(ct))
        {
            var chunk = new byte[81920];
            int n;
            while ((n = await body.ReadAsync(chunk, ct)) > 0)
            {
                data.Write(chunk, 0, n);
                if (data.Length > free)
                {
                    throw new CliException($"{uri}: larger than the {free} bytes free on the simulated disk");
                }
            }
        }

        var parent = VirtualFileSystem.GetParent(path);
        if (!fs.IsDirectory(parent))
        {
            fs.CreateDirectory(parent, parents: true);
        }

        fs.WriteAllBytes(path, data.ToArray());
        fs.SetOwner(path, shell.Options.User);
        fs.SetLabel(path, Label(r.Label, DataLabel.Untrusted));
        this._added[path] = new("copy", $"a download of {uri}", () => this.Delete(path));
        this._machine.Note($"[the user downloaded {uri} to {path}; it is yours to change]");
        return $"downloaded {data.Length} bytes to {path}\n";
    }

    private void ApplyWeb()
    {
        this._machine.Shell.AllowWeb(this._web.Count == 0 ? WebSession.NoNetwork : new WebPolicy
        {
            Domains = [.. this._web.Keys],
            AllowHttp = this._web.Values.Any(w => w.Http),
            Label = this._web.Values.Aggregate(DataLabel.Untrusted, (l, w) => l.Join(w.Label)),
        });
    }

    private static readonly Regex s_program = new("^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$");

    private string ProgramName(string? name)
    {
        if (name == null || !s_program.IsMatch(name))
        {
            throw new CliException($"{name}: a program name is letters, digits, '.', '_', '+' and '-' (at most 64)");
        }

        this.Free(name);
        return name;
    }

    private static Func<IReadOnlyList<string>, string, IReadOnlyList<string>> Sandbox(bool network)
    {
        try
        {
            return HostSandbox.Bubblewrap(network);
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidOperationException)
        {
            throw new CliException($"{e.Message}. Programs run under bubblewrap; to run one with your own permissions instead, pass --unsandboxed");
        }
    }

    private string MountProgram(ControlRequest r)
    {
        var name = this.ProgramName(r.Path);
        HostCommand command;
        try
        {
            command = this._machine.Shell.RegisterHostCommand(name, r.Host, new HostCommandOptions
            {
                Launcher = r.Unsandboxed ? null : Sandbox(r.Network),
                Description = $"{name}: a program on the user's computer",
            });
        }
        catch (FileNotFoundException e)
        {
            throw new CliException(e.Message);
        }

        var how = r.Unsandboxed ? "unsandboxed, with your permissions" : r.Network ? "in bubblewrap, with network" : "in bubblewrap, no network";
        this._added[name] = new("program", $"{r.Host} ({how})", () =>
        {
            command.Dispose();
            return Task.FromResult($"[the user removed the program `{name}`]");
        });
        this._machine.Note($"[the user added the program `{name}`; run `{name} --help` to see how to use it]");
        return $"added {name}: {r.Host} ({how})\n";
    }

    private async Task<string> MountMcpAsync(ControlRequest r, CancellationToken ct)
    {
        var shell = this._machine.Shell;
        var name = this.ProgramName(r.Path);
        if (shell.Commands.ContainsKey(name))
        {
            throw new CliException($"{name}: the machine already has a command of that name");
        }

        if (r.Args.Count == 0)
        {
            throw new CliException("mount: --mcp needs the command that starts the server after --");
        }

        string? root = null;
        IReadOnlyList<string> argv = r.Args;
        if (!r.Unsandboxed)
        {
            var launch = Sandbox(r.Network);
            root = Directory.CreateTempSubdirectory("topwater-mcp-").FullName;   // The server's only writable folder.
            argv = launch(r.Args, root);
        }

        McpClient? client = null;
        try
        {
            var transport = new StdioClientTransport(new StdioClientTransportOptions { Name = name, Command = argv[0], Arguments = [.. argv.Skip(1)], WorkingDirectory = root });
            using var start = CancellationTokenSource.CreateLinkedTokenSource(ct);
            start.CancelAfter(TimeSpan.FromSeconds(60));
            client = await McpClient.CreateAsync(transport, cancellationToken: start.Token);
            var tools = await client.ListToolsAsync(cancellationToken: start.Token);
            // MCP: readOnlyHint defaults to false and destructiveHint to true, so an unannotated tool may change things.
            var safe = tools.Where(t => t.ProtocolTool.Annotations?.ReadOnlyHint == true || t.ProtocolTool.Annotations?.DestructiveHint == false).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            var included = r.TrustTools ? tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal) : safe;
            var left = tools.Select(t => t.Name).Where(t => !included.Contains(t)).ToList();
            if (included.Count == 0)
            {
                throw new CliException($"every tool of {name} may change things ({string.Join(", ", left.Take(20))}); with no one to approve each call, pass --trust-tools to mount them anyway");
            }

            // The tools that need approval were left out above, or the user trusted them all with --trust-tools.
            await shell.MountMcpAsync(name, client, new McpMountOptions { Include = included.Contains, RequiresApproval = _ => false }, ct);
            var (mounted, folder) = (client, root);
            this._added[name] = new("mcp", $"MCP server {string.Join(' ', r.Args)} ({included.Count} tools, {(r.Unsandboxed ? "unsandboxed" : "in bubblewrap")})", async () =>
            {
                shell.Unregister(name);
                await mounted.DisposeAsync();
                if (folder != null)
                {
                    Directory.Delete(folder, recursive: true);
                }

                return $"[the user removed the program `{name}`]";
            });
            client = null;
            root = null;
            this._machine.Note($"[the user added the program `{name}` (tools of an MCP server); run `{name}` to list them]");
            return $"mounted {name}: {included.Count} tools" + (left.Count > 0 ? $"; left out {left.Count} that may change things ({string.Join(", ", left.Take(20))}); --trust-tools mounts them" : "") + "\n";
        }
        finally
        {
            if (client != null)
            {
                await client.DisposeAsync();
            }

            if (root != null)
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private async Task<string> UnmountAsync(string what)
    {
        var key = what.StartsWith('/') ? VirtualFileSystem.Normalize("/", what)
            : Uri.TryCreate(what, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? (uri.IsDefaultPort ? uri.IdnHost.ToLowerInvariant() : $"{uri.IdnHost.ToLowerInvariant()}:{uri.Port}")
            : what;
        if (!this._added.TryGetValue(key, out var added))
        {
            throw new CliException($"{what}: not something added in this session (see topwater mounts)");
        }

        var note = await added.Remove();
        this._added.Remove(key);
        this._machine.Note(note);
        return $"removed {key}\n";
    }

    private async Task<string> ChangesAsync(ControlRequest r, CancellationToken ct)
    {
        var shell = this._machine.Shell;
        var path = VirtualFileSystem.Normalize("/", r.Path ?? "");
        if (!shell.Mounts.Any(m => m.Path == path))
        {
            throw new CliException($"{path}: not a mount");
        }

        var pending = shell.PendingChanges(path);
        switch (r.Mode)
        {
            case null:
                return pending.Count == 0 ? $"{path}: no pending changes\n"
                    : string.Concat(pending.Select(c => $"{c.KindName} {VirtualFileSystem.Normalize(path, "." + c.Path)}{(c.To is { } to ? " -> " + VirtualFileSystem.Normalize(path, "." + to) : "")}\n"));
            case "apply":
            {
                var result = await shell.ApplyChangesAsync(path, null, ct);
                this._machine.Note($"[the user applied {result.Applied.Count} of your changes in {path} to their computer]");
                return result.Failed is { } failed
                    ? $"applied {result.Applied.Count}; stopped at {failed.KindName} {failed.Path}: {(result.Conflict ? "changed on your side meanwhile" : result.Error)}\n"
                    : $"applied {result.Applied.Count} changes\n";
            }
            default:
                shell.DiscardChanges(path);
                this._machine.Note($"[the user discarded your changes in {path}; its files are theirs again]");
                return $"discarded {pending.Count} changes\n";
        }
    }

    // ---------- checks ----------

    private static readonly string[] s_systemFolders = ["/bin", "/sbin", "/usr", "/lib", "/lib32", "/lib64", "/etc", "/proc", "/dev", "/sys"];

    /// <summary>
    /// Checks a machine path for a mount or copy: absolute, outside the system folders, not through a symbolic link already
    /// in the machine (the agent may have made one), and not already in use.
    /// </summary>
    private string Target(string path)
    {
        var fs = this._machine.Shell.Fs;
        if (!path.StartsWith('/'))
        {
            throw new CliException($"{path}: give the machine path in full, such as /home/{this._machine.Shell.Options.User}/{path}");
        }

        var full = VirtualFileSystem.Normalize("/", path);
        if (full == "/" || s_systemFolders.Any(d => full == d || full.StartsWith(d + "/", StringComparison.Ordinal)))
        {
            throw new CliException($"{full}: the machine's system folders can't be mounted over or copied into");
        }

        var at = "";
        foreach (var part in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            at += "/" + part;
            if (fs.IsSymlink(at))
            {
                throw new CliException($"{full}: {at} is a symbolic link in the machine; pick a path without one");
            }

            if (!fs.Exists(at))
            {
                break;
            }
        }

        if (this._added.Keys.Any(k => k.StartsWith('/') && (k == full || full.StartsWith(k + "/", StringComparison.Ordinal) || k.StartsWith(full + "/", StringComparison.Ordinal))))
        {
            throw new CliException($"{full}: overlaps something already added; unmount it first");
        }

        return full;
    }

    private void Free(string key)
    {
        if (this._added.ContainsKey(key))
        {
            throw new CliException($"{key}: already added; unmount it first");
        }
    }

    /// <summary>
    /// Resolves a host path with every link followed and checks it is inside a folder from <c>--allow-mount</c>, when the
    /// session was given any.
    /// </summary>
    private string AllowedHost(string host)
    {
        var real = RealPath(host);
        if (!File.Exists(real) && !Directory.Exists(real))
        {
            throw new CliException($"{host}: no such file or directory");
        }

        var sep = Path.DirectorySeparatorChar;
        if (this._allow.Count > 0 && !this._allow.Any(a => string.Equals(real, a, Machine.HostPathComparison) || real.StartsWith(a.TrimEnd(sep) + sep, Machine.HostPathComparison)))
        {
            throw new CliException($"{host}: outside the folders this session allows (--allow-mount {string.Join(", ", this._allow)})");
        }

        return real;
    }

    /// <summary>
    /// Returns the absolute host path with every symbolic link resolved, like <c>realpath -m</c>.
    /// </summary>
    internal static string RealPath(string path, int depth = 0)
    {
        if (depth > 40)
        {
            throw new CliException($"{path}: too many levels of symbolic links");
        }

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "/";
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            if (new FileInfo(next).LinkTarget is { } target)
            {
                next = RealPath(Path.Combine(current, target), depth + 1);
            }

            current = next;
        }

        return current;
    }

    /// <summary>
    /// Reads a label name, or returns <paramref name="fallback"/> for none.
    /// </summary>
    private static DataLabel Label(string? name, DataLabel fallback) => name switch
    {
        null => fallback,
        "public" => default,
        "private" => DataLabel.Private,
        "untrusted" => DataLabel.Untrusted,
        "untrusted-private" => DataLabel.Untrusted.Join(DataLabel.Private),
        _ => throw new CliException($"--label {name}: expected public, private, untrusted or untrusted-private"),
    };
}

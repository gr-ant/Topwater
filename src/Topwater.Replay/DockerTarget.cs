// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Replay;

/// <summary>
/// Provides options for <see cref="DockerTarget"/>.
/// </summary>
public sealed class DockerTargetOptions
{
    /// <summary>
    /// Gets the base image. The default is the Ubuntu release that Topwater imitates.
    /// </summary>
    public string Image { get; init; } = "ubuntu:24.04";
    /// <summary>
    /// Gets the apt packages to add on top of <see cref="Image"/>, so the real machine has the programs that Topwater provides
    /// and the base image lacks.
    /// </summary>
    /// <remarks>
    /// The image with the packages is built once and then cached as a local image; building it needs the network. When the
    /// list is empty, the image is used as it is.
    /// </remarks>
    public IReadOnlyList<string> Packages { get; init; } = ["jq", "tree", "file", "less", "bc", "zip", "unzip", "xxd", "bsdextrautils", "procps"];
    /// <summary>
    /// Gets the longest time one call may run. Past it the call is killed and returns 124, like Topwater's time limit.
    /// </summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>
    /// Gets a value indicating whether the container has a network. It is off by default, as Topwater has none.
    /// </summary>
    public bool Network { get; init; }
    /// <summary>
    /// Gets the most bytes read from one docker command's standard output, and separately from its standard error.
    /// </summary>
    /// <remarks>
    /// Past the limit the command is killed and the call throws <see cref="InvalidOperationException"/>, so a recording of
    /// <c>yes</c> cannot use up the host's memory. The default, 64 MiB, is twice what one Topwater call can print at the
    /// default <see cref="ShellOptions.MaxStringBytes"/>.
    /// </remarks>
    public long MaxOutputBytes { get; init; } = 64L << 20;
    /// <summary>
    /// Gets the docker program to run: a name on PATH, or a path.
    /// </summary>
    public string Docker { get; init; } = "docker";
}

/// <summary>
/// Replays on real bash in a throwaway Docker container that starts from a snapshot's files, user, host name, working
/// directory and exported variables.
/// </summary>
/// <remarks>
/// Each call is a fresh <c>bash -c</c>. The working directory, variables and functions are saved after each call and
/// restored before the next, so state carries over as in a Topwater shell; aliases and shell options don't.
/// </remarks>
public sealed class DockerTarget : IReplayTarget
{
    private const string StateDir = "/run/topwater-replay";
    private readonly DockerTargetOptions _o;
    private readonly string _container, _user;
    private readonly List<string> _env;

    private DockerTarget(DockerTargetOptions o, string container, string user, List<string> env, string image)
    {
        this._o = o; this._container = container; this._user = user; this._env = env; this.Name = "docker " + image;
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <summary>
    /// Starts a container that holds <paramref name="start"/>'s machine.
    /// </summary>
    /// <param name="start">The snapshot to start from.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    /// <param name="ct">The token to monitor for cancellation requests.</param>
    /// <returns>The started target.</returns>
    /// <exception cref="ArgumentException">The snapshot's user is not an account name a container can hold.</exception>
    /// <exception cref="InvalidOperationException">A docker command failed while the container was being set up.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The docker program could not be started.</exception>
    public static Task<DockerTarget> StartAsync(ShellSnapshot start, DockerTargetOptions? options = null, CancellationToken ct = default) =>
        OffContext.Run(() => StartCoreAsync(start, options, ct));

    private static async Task<DockerTarget> StartCoreAsync(ShellSnapshot start, DockerTargetOptions? options, CancellationToken ct)
    {
        var o = options ?? new DockerTargetOptions();
        var image = await EnsureImageAsync(o, ct).ConfigureAwait(false);
        var shell = new Shell(new ShellOptions { User = start.User, Hostname = start.Hostname, MaxFileSystemBytes = long.MaxValue, MaxExtractEntries = int.MaxValue });
        shell.Restore(start);
        var pristine = new Shell(new ShellOptions { User = start.User, Hostname = start.Hostname });
        var container = "topwater-replay-" + Guid.NewGuid().ToString("N")[..12];
        if (!s_accountName.IsMatch(start.User))
        {
            throw new ArgumentException($"snapshot user {start.User} is not an account name a container can hold");
        }
        // Commands may come from untrusted recordings, so bound memory, swap, CPU, processes and file size. Grant no capabilities
        // beyond what the root setup step needs to write the files with their owners, and let nothing gain privileges (setuid).
        var run = new List<string>
        {
            "run", "-d", "--rm", "--log-driver", "none", "--name", container, "--hostname", start.Hostname, "--memory", "1g", "--memory-swap", "1g", "--cpus", "1",
            "--pids-limit", "512", "--ulimit", "fsize=1073741824", "--cap-drop", "ALL",
            "--cap-add", "CHOWN", "--cap-add", "DAC_OVERRIDE", "--cap-add", "FOWNER", "--security-opt", "no-new-privileges",
        };
        if (!o.Network)
        {
            run.AddRange(["--network", "none"]);
        }

        run.AddRange([image, "sleep", "infinity"]);
        await RunDockerAsync(o, run, null, ct, check: true).ConfigureAwait(false);
        // Run by number, not by name: the snapshot's files replace /etc/passwd, so a name could map to any uid. Only a root
        // snapshot runs as root (with the three capabilities above).
        var id = start.User == "root" ? "0:0" : "1000:1000";
        var target = new DockerTarget(o, container, id, [], image);
        try
        {
            var (tar, owners) = FilesTar(shell, pristine);
            var setup = new StringBuilder("set -e\n");
            var user = Quote(start.User);
            if (start.User != "root")
            {
                setup.Append($"userdel -r ubuntu 2>/dev/null || true\nid -u {user} >/dev/null 2>&1 || useradd -m -u 1000 -s /bin/bash {user}\nchmod 750 /home/{user}\n");
            }
            // An owner that no account can be named after keeps only its number.
            foreach (var (name, uid) in owners)
            {
                if (name != "root" && name != start.User && s_accountName.IsMatch(name))
                {
                    setup.Append($"id -u {Quote(name)} >/dev/null 2>&1 || useradd -M -u {uid} {Quote(name)}\n");
                }
            }

            setup.Append($"mkdir -p {StateDir}\nchown {user} {StateDir}\n");
            await target.ExecAsync(["-u", "root"], ["bash", "-c", setup.ToString()], null, ct, check: true).ConfigureAwait(false);
            if (tar.Length > 0)
            {
                await target.ExecAsync(["-i", "-u", "root"], ["tar", "-xpf", "-", "-C", "/", "--numeric-owner"], tar, ct, check: true).ConfigureAwait(false);
            }

            // The session: exported variables become the environment; the rest, and the functions, become the saved state.
            var env = new StringBuilder();
            foreach (var (k, v) in shell.Environment)
            {
                if (k is not ("PWD" or "OLDPWD" or "SHLVL" or "_") && s_variableName.IsMatch(k))
                {
                    env.Append($"export {k}={Quote(v)}\n");
                }
            }

            var state = Encoding.UTF8.GetBytes(env.ToString());
            await target.ExecAsync(["-i", "-u", id], ["bash", "-c", $"cat > {StateDir}/env && printf %s {Quote(shell.Cwd)} > {StateDir}/cwd"], state, ct, check: true).ConfigureAwait(false);
            target._env.AddRange(new[] { "HOME", "USER", "LOGNAME", "SHELL", "PATH", "LANG", "TERM" }.Where(shell.Environment.ContainsKey).Select(k => $"{k}={shell.Environment[k]}"));
            return target;
        }
        catch
        {
            await target.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Runs <c>docker version</c> to check whether a daemon answers, so tests can skip when docker is missing.
    /// </summary>
    /// <param name="docker">The docker program to run: a name on PATH, or a path.</param>
    /// <returns><see langword="true"/> when a daemon answers; otherwise, <see langword="false"/>.</returns>
    public static Task<bool> IsAvailableAsync(string docker = "docker") =>
        OffContext.Run(() => IsAvailableCoreAsync(docker));

    private static async Task<bool> IsAvailableCoreAsync(string docker)
    {
        try { return (await RunDockerAsync(new DockerTargetOptions { Docker = docker }, ["version", "--format", "{{.Server.Version}}"], null, default).ConfigureAwait(false)).Code == 0; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // Restores the state, runs the command, and saves the state on the way out (also after `exit N`).
    private const string Wrapper = $$"""
        __tw_s={{StateDir}}
        [ -r $__tw_s/env ] && . $__tw_s/env 2>/dev/null
        cd "$(cat $__tw_s/cwd 2>/dev/null)" 2>/dev/null || cd
        __tw_save() {
          __tw_rc=$?
          {
            for __tw_v in $(compgen -v); do
              case $__tw_v in BASH*|EUID|PPID|UID|SHELLOPTS|BASHOPTS|FUNCNAME|GROUPS|DIRSTACK|PIPESTATUS|RANDOM|SRANDOM|SECONDS|LINENO|EPOCH*|HISTCMD|_|OLDPWD|PWD|SHLVL|COPROC*|__tw_*) continue;; esac
              __tw_d=$(declare -p "$__tw_v" 2>/dev/null) || continue
              __tw_a=${__tw_d#declare }; __tw_a=${__tw_a%% *}
              [[ $__tw_a == *r* ]] && continue
              printf '%s\n' "${__tw_d/#declare /declare -g }"
            done
            for __tw_v in $(compgen -A function); do [[ $__tw_v == __tw_* ]] || declare -f "$__tw_v"; done
          } > $__tw_s/env.new 2>/dev/null && mv -f $__tw_s/env.new $__tw_s/env
          pwd > $__tw_s/cwd 2>/dev/null
          exit $__tw_rc
        }
        trap __tw_save EXIT
        eval "$1"
        """;

    /// <inheritdoc/>
    public Task<ShellResult> RunAsync(string command, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => this.RunCoreAsync(command, cancellationToken));

    private async Task<ShellResult> RunCoreAsync(string command, CancellationToken cancellationToken)
    {
        var flags = new List<string> { "-u", this._user, "-w", "/" };
        foreach (var e in this._env)
        {
            flags.AddRange(["-e", e]);
        }

        var seconds = Math.Max(1, (int)this._o.CallTimeout.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (code, stdout, stderr) = await this.ExecAsync(flags, ["timeout", "-k", "5", seconds, "bash", "-c", Wrapper, "bash", command], null, cancellationToken).ConfigureAwait(false);
        return new ShellResult(stdout, stderr, code);
    }

    /// <summary>
    /// Removes the container.
    /// </summary>
    /// <returns>A task that completes when the container is removed, or when removing it failed.</returns>
    public async ValueTask DisposeAsync()
    {
        try { await RunDockerAsync(this._o, ["rm", "-f", this._container], null, default).ConfigureAwait(false); } catch (Exception) { /* Best effort. */ }
    }

    private Task<(int Code, string Stdout, string Stderr)> ExecAsync(List<string> flags, IEnumerable<string> argv, byte[]? stdin, CancellationToken ct, bool check = false) =>
        RunDockerAsync(this._o, ["exec", .. flags, this._container, .. argv], stdin, ct, check);

    private static async Task<(int Code, string Stdout, string Stderr)> RunDockerAsync(DockerTargetOptions o, IEnumerable<string> args, byte[]? stdin, CancellationToken ct, bool check = false)
    {
        var psi = new ProcessStartInfo(o.Docker) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin != null, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        async Task<string> Read(Stream s)
        {
            try { return await ReadCappedAsync(s, o.MaxOutputBytes, args.Take(2), ct).ConfigureAwait(false); }
            catch { try { p.Kill(entireProcessTree: true); } catch (Exception) { /* It is already gone. */ } throw; }
        }
        var outTask = Read(p.StandardOutput.BaseStream);
        var errTask = Read(p.StandardError.BaseStream);
        if (stdin != null)
        {
            await p.StandardInput.BaseStream.WriteAsync(stdin, ct).ConfigureAwait(false);
            p.StandardInput.Close();
        }
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        var result = (p.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        if (check && result.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {string.Join(' ', args.Take(3))} failed ({result.ExitCode}): {result.Item3.Trim()}");
        }

        return result;
    }

    private static async Task<string> ReadCappedAsync(Stream s, long max, IEnumerable<string> what, CancellationToken ct)
    {
        var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > max)
            {
                throw new InvalidOperationException($"docker {string.Join(' ', what)}: the output is more than {max} bytes (DockerTargetOptions.MaxOutputBytes); stopped reading");
            }

            ms.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<string> EnsureImageAsync(DockerTargetOptions o, CancellationToken ct)
    {
        if (o.Packages.Count == 0)
        {
            return o.Image;
        }

        var dockerfile = $"FROM {o.Image}\nRUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends {string.Join(' ', o.Packages)} && rm -rf /var/lib/apt/lists/*\n";
        var tag = "topwater-replay:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dockerfile)))[..12].ToLowerInvariant();
        if ((await RunDockerAsync(o, ["image", "inspect", tag], null, ct).ConfigureAwait(false)).Code == 0)
        {
            return tag;
        }

        await RunDockerAsync(o, ["build", "-t", tag, "-"], Encoding.UTF8.GetBytes(dockerfile), ct, check: true).ConfigureAwait(false);
        return tag;
    }

    /// <summary>
    /// Builds a tar of what the snapshot adds to a fresh machine: the files and directories a new shell doesn't have, or has
    /// differently.
    /// </summary>
    /// <remarks>
    /// What the simulation invents (/proc, /sys, /dev, and the program stubs in /usr/bin and /bin) stays out; the image
    /// provides the real ones.
    /// </remarks>
    private static (byte[] Tar, Dictionary<string, int> Owners) FilesTar(Shell shell, Shell pristine)
    {
        var owners = new Dictionary<string, int>(StringComparer.Ordinal) { ["root"] = 0, [shell.Options.User] = shell.Options.User == "root" ? 0 : 1000 };
        int Uid(string owner) => owners.TryGetValue(owner, out var id) ? id : owners[owner] = 1001 + owners.Count;
        var stub = pristine.Fs.ReadAllBytes("/usr/bin/ls");
        var ms = new MemoryStream();
        using (var tar = new TarWriter(ms, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Walk(string dir)
            {
                foreach (var name in shell.Fs.List(dir))
                {
                    var path = dir == "/" ? "/" + name : dir + "/" + name;
                    if (path is "/proc" or "/sys" or "/dev")
                    {
                        continue;
                    }
                    // Links are never followed: a link goes in as the link it is, so a loop or a fan-out of links costs one entry each.
                    var st = shell.Fs.Stat(path, follow: false);
                    bool known = pristine.Fs.Exists(path, follow: false);
                    if (st.IsSymlink)
                    {
                        if (!known || pristine.Fs.Stat(path, follow: false).LinkTarget != st.LinkTarget)
                        {
                            Add(path, st, null);
                        }

                        continue;
                    }
                    if (st.IsDirectory)
                    {
                        if (!known || pristine.Fs.Stat(path, follow: false) is var p && (p.Mode != st.Mode || p.Owner != st.Owner))
                        {
                            Add(path, st, null);
                        }

                        Walk(path);
                        continue;
                    }
                    var bytes = shell.Fs.ReadAllBytes(path);
                    if (bytes.AsSpan().SequenceEqual(stub))
                    {
                        continue;
                    }

                    if (known && pristine.Fs.Stat(path, follow: false) is var q && q.Mode == st.Mode && q.Owner == st.Owner && pristine.Fs.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    {
                        continue;
                    }

                    Add(path, st, bytes);
                }
            }
            void Add(string path, FileStat st, byte[]? bytes)
            {
                var type = st.IsSymlink ? TarEntryType.SymbolicLink : bytes == null ? TarEntryType.Directory : TarEntryType.RegularFile;
                var entry = new PaxTarEntry(type, path.TrimStart('/'))
                {
                    Mode = (UnixFileMode)(st.Mode & 0xFFF), Uid = Uid(st.Owner), Gid = Uid(st.Owner), UserName = st.Owner, GroupName = st.Owner,
                    ModificationTime = new DateTimeOffset(DateTime.SpecifyKind(st.Modified.ToUniversalTime(), DateTimeKind.Utc)),
                };
                if (st.IsSymlink)
                {
                    entry.LinkName = st.LinkTarget!;
                }
                else if (bytes != null)
                {
                    entry.DataStream = new MemoryStream(bytes);
                }

                tar.WriteEntry(entry);
            }
            Walk("/");
        }
        return (ms.ToArray(), owners);
    }

    private static readonly System.Text.RegularExpressions.Regex s_accountName = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,31}\z"), s_variableName = new(@"^[A-Za-z_][A-Za-z0-9_]*\z");

    private static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
}

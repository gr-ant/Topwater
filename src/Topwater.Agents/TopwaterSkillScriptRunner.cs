// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;

namespace Topwater.Agents;

/// <summary>
/// Runs Agent Skills scripts in a Topwater <see cref="Shell"/>: the runner for file-based scripts that Agent Framework's
/// <see cref="AgentSkillsProvider"/> takes, as in <c>new AgentSkillsProvider("skills", new TopwaterSkillScriptRunner(shell).RunAsync)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Before a script runs, the skill's folder is copied from the host into the machine as a read-only mount at
/// <c>/skills/&lt;name&gt;/</c>, labelled with <see cref="TopwaterSkillScriptRunnerOptions.Label"/>. The copy is bounded
/// (<see cref="TopwaterSkillScriptRunnerOptions.MaxEntries"/>, <see cref="TopwaterSkillScriptRunnerOptions.MaxBytes"/>,
/// <see cref="TopwaterSkillScriptRunnerOptions.MaxDepth"/>), skips symbolic links and devices, and is made again only when
/// the folder's content changes.
/// </para>
/// <para>
/// The script then runs as one command of the shell, under its call lock, limits, effect approvals, labels and audit trail,
/// like a call of <see cref="TopwaterShellExecutor"/>, and the result is the framework's shell result text. The arguments
/// must be a JSON array of strings; each reaches the script as one word, never as shell syntax. A <c>.sh</c> script runs
/// in Topwater's bash. A <c>.py</c>, <c>.js</c> or <c>.ps1</c> script runs through <c>python3</c>, <c>node</c> or
/// <c>pwsh</c> only if the host gave the shell a program of that name (an <see cref="Shell.Register(string, CommandHandler, string, string?)"/>
/// command or <see cref="HostCommandExtensions.RegisterHostCommand"/>, or for Python the sandboxed <c>python3</c> of the
/// Topwater.Python package); otherwise it fails as bash would, with <c>command not found</c> and exit code 127.
/// </para>
/// </remarks>
[Experimental("TW013")]
public sealed class TopwaterSkillScriptRunner
{
    /// <summary>
    /// The directory of the machine that holds the skills' copies.
    /// </summary>
    public const string SkillsRoot = "/skills";

    /// <summary>
    /// The most arguments a script takes (1,024).
    /// </summary>
    public const int MaxArguments = 1_024;

    /// <summary>
    /// The most characters a script's arguments take together (65,536).
    /// </summary>
    public const int MaxArgumentsLength = 65_536;

    private static readonly Dictionary<string, string> s_interpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        [".sh"] = "bash",
        [".py"] = "python3",
        [".js"] = "node",
        [".ps1"] = "pwsh",
    };

    private static readonly Regex s_name = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant);

    private readonly Shell _shell;
    private readonly TopwaterSkillScriptRunnerOptions _options;
    private readonly TopwaterShellExecutor _executor;

    /// <summary>
    /// Initializes a new instance of the <see cref="TopwaterSkillScriptRunner"/> class.
    /// </summary>
    /// <param name="shell">The shell the scripts run in.</param>
    /// <param name="options">The label and limits of the skills' copies, or <see langword="null"/> for the defaults.</param>
    /// <exception cref="ArgumentNullException"><paramref name="shell"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit in <paramref name="options"/> is less than 1.</exception>
    public TopwaterSkillScriptRunner(Shell shell, TopwaterSkillScriptRunnerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDepth, 1);

        this._shell = shell;
        this._options = options;
        this._executor = new TopwaterShellExecutor(shell);
    }

    /// <summary>
    /// Gets the shell the scripts run in.
    /// </summary>
    public Shell Shell => this._shell;

    /// <summary>
    /// Runs a skill's script in the shell; this method is an <see cref="AgentFileSkillScriptRunner"/>.
    /// </summary>
    /// <param name="skill">The skill that owns the script.</param>
    /// <param name="script">The script to run.</param>
    /// <param name="arguments">The model's arguments: a JSON array of strings, or nothing.</param>
    /// <param name="serviceProvider">Not used.</param>
    /// <param name="cancellationToken">A token that cancels the run.</param>
    /// <returns>
    /// The result as text for the model, as the framework's shell tool gives it: standard output, <c>stderr: ...</c> when
    /// there is any, and <c>exit_code: N</c>. Arguments that aren't a JSON array of strings, and a skill folder past the limits, give an <c>Error: ...</c>
    /// text and run nothing.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="skill"/> or <paramref name="script"/> is <see langword="null"/>.</exception>
    public async Task<object?> RunAsync(AgentFileSkill skill, AgentFileSkillScript script, JsonElement? arguments, IServiceProvider? serviceProvider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentNullException.ThrowIfNull(script);

        string name = skill.Frontmatter.Name;
        if (name.Length > 64 || !s_name.IsMatch(name))
        {
            return "Error: the skill's name must be lowercase letters, digits and hyphens, at most 64 characters.";
        }

        if (ParseArguments(arguments, out List<string> args) is { } argumentError)
        {
            return argumentError;
        }

        string relative = Path.GetRelativePath(skill.Path, script.FullPath).Replace(Path.DirectorySeparatorChar, '/');
        if (Path.IsPathRooted(relative) || relative.Split('/').Any(s => s is ".." or "." or ""))
        {
            return "Error: the script is not inside its skill's folder.";
        }

        string extension = Path.GetExtension(relative);
        if (!s_interpreters.TryGetValue(extension, out string? interpreter))
        {
            return $"Error: no interpreter for '{extension}' scripts; this runner runs .sh, .py, .js and .ps1.";
        }

        // shortcut: the host folder is read and hashed on every run (bounded by the options); cache by modification
        // time if a host runs large skills often.
        SkillCopy copy;
        try
        {
            copy = await this.CopyAsync(skill.Path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is MountSourceException or IOException or UnauthorizedAccessException)
        {
            return $"Error: the skill's folder can't be copied into the machine: {e.Message}";
        }

        if (!copy.Files.ContainsKey("/" + relative))
        {
            return "Error: the script is not in the skill's copy (a link, or past the copy's limits).";
        }

        string mountPoint = $"{SkillsRoot}/{name}";
        string command = string.Join(' ', [interpreter, Quote($"{mountPoint}/{relative}"), .. args.Select(Quote)]);
        return await this._shell.RunGatedAsync(async () =>
        {
            // The label is part of the id, so a copy mounted under another label is never reused.
            if (await this.MountAsync(mountPoint, name, $"{name}@{copy.Hash}.{this._options.Label.Bits}", copy.Files, cancellationToken).ConfigureAwait(false) is { } mountError)
            {
                return mountError;
            }

            return (object?)(await this._executor.RunAsync(command, cancellationToken).ConfigureAwait(false)).FormatForModel();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string? ParseArguments(JsonElement? arguments, out List<string> args)
    {
        args = [];
        if (arguments is not { } json || json.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        const string Shape = "Error: the arguments must be a JSON array of strings, such as [\"--input\", \"data.csv\"].";
        if (json.ValueKind != JsonValueKind.Array)
        {
            return Shape;
        }

        int length = 0;
        foreach (JsonElement item in json.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return Shape;
            }

            string value = item.GetString()!;
            if (value.Contains('\0'))
            {
                return "Error: an argument can't contain a NUL character.";
            }

            length += value.Length;
            args.Add(value);
            if (args.Count > MaxArguments || length > MaxArgumentsLength)
            {
                return $"Error: at most {MaxArguments} arguments of {MaxArgumentsLength} characters in all.";
            }
        }

        return null;
    }

    // Single quotes keep every character literal; a quote itself is closed, escaped and reopened.
    private static string Quote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private sealed record SkillCopy(string Hash, Dictionary<string, byte[]?> Files);

    private async Task<SkillCopy> CopyAsync(string folder, CancellationToken cancellationToken)
    {
        // LocalFolderSource lists without links or devices and opens without following a link, so the walk stays in the folder.
        LocalFolderSource host;
        try
        {
            host = new LocalFolderSource(folder);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Not the exception's message: it names the host's path, which the model needn't see.
            throw new MountSourceException("the folder can't be opened");
        }

        var files = new Dictionary<string, byte[]?>(StringComparer.Ordinal) { ["/"] = null };
        long bytes = 0;
        var pending = new Stack<(string Path, int Depth)>([("/", 0)]);
        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Pop();
            foreach (MountEntry entry in await host.ListAsync(dir, this._options.MaxEntries + 1, cancellationToken).ConfigureAwait(false))
            {
                // shortcut: a name LocalFolderSource can't read back is skipped, as links are; on Windows names with ':' and
                // reserved names still fail the copy instead.
                if (entry.Name.Contains('\\'))
                {
                    continue;
                }

                string path = dir == "/" ? "/" + entry.Name : dir + "/" + entry.Name;
                if (files.Count > this._options.MaxEntries)
                {
                    throw new IOException($"more than {this._options.MaxEntries} files and folders");
                }

                if (entry.IsDir)
                {
                    if (depth + 1 >= this._options.MaxDepth)
                    {
                        throw new IOException($"folders nested more than {this._options.MaxDepth} deep");
                    }

                    files[path] = null;
                    pending.Push((path, depth + 1));
                    continue;
                }

                if (entry.Size > this._options.MaxBytes - bytes)
                {
                    throw new IOException($"more than {this._options.MaxBytes} bytes");
                }

                // The read is bounded too, for a file that grew since it was listed.
                byte[] data = await host.ReadAsync(path, this._options.MaxBytes - bytes, cancellationToken).ConfigureAwait(false);
                bytes += data.Length;
                if (bytes > this._options.MaxBytes)
                {
                    throw new IOException($"more than {this._options.MaxBytes} bytes");
                }

                files[path] = data;
            }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, data) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{path}\0{(data is null ? "d" : data.Length)}\0"));
            hash.AppendData(data ?? []);
        }

        return new SkillCopy(Convert.ToHexString(hash.GetHashAndReset())[..16].ToLowerInvariant(), files);
    }

    // Runs under the call lock, so no command sees the mount point between the unmount and the mount.
    private async Task<string?> MountAsync(string mountPoint, string name, string id, Dictionary<string, byte[]?> files, CancellationToken cancellationToken)
    {
        var current = this._shell.MountTable.Items.Find(m => m.Path == mountPoint);
        if (current is { Available: true } && current.Type == SkillSource.SourceType && current.Id == id)
        {
            return null;
        }

        try
        {
            if (current is not null)
            {
                // Only a skill's own copy is replaced; a mount the host put there stays, with its pending changes.
                if (current.Type != SkillSource.SourceType)
                {
                    return $"Error: the skill can't be mounted: {mountPoint} is already a mount point.";
                }

                this._shell.Unmount(mountPoint);
            }

            await this._shell.MountAsync(mountPoint, new SkillSource(id, files), new MountOptions
            {
                Mode = MountMode.ReadOnly,
                Label = this._options.Label,
                Description = $"the Agent Skill {name}, read-only",
            }, cancellationToken).ConfigureAwait(false);

            // A mount fetches files as commands name them; a host program that mirrors /skills, or a script reading a path
            // it builds, needs them all now. The copy is in memory and bounded, so fetching it all is cheap.
            var mount = this._shell.MountTable.Items.Find(m => m.Path == mountPoint)!;
            await mount.RevealAsync(mountPoint, deep: true).ConfigureAwait(false);
            await mount.FetchAsync(mount.StubsUnder(mountPoint)).ConfigureAwait(false);
            return null;
        }
        catch (Exception e) when (e is ArgumentException or ShellException or MountSourceException)
        {
            return $"Error: the skill can't be mounted: {e.Message}";
        }
    }

    /// <summary>
    /// Serves a skill's copy, read-only, from memory.
    /// </summary>
    private sealed class SkillSource(string id, Dictionary<string, byte[]?> files) : IMountSource
    {
        public const string SourceType = "skill";

        public string Type => SourceType;

        public string Id => id;

        public MountCapabilities Capabilities => MountCapabilities.None;

        public Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken)
        {
            if (!files.TryGetValue(path, out byte[]? dir) || dir is not null)
            {
                throw new MountSourceException($"{path}: No such file or directory");
            }

            string prefix = path == "/" ? "/" : path + "/";
            return Task.FromResult<IReadOnlyList<MountEntry>>([.. files.Keys
                .Where(p => p.Length > prefix.Length && p.StartsWith(prefix, StringComparison.Ordinal) && p.IndexOf('/', prefix.Length) < 0)
                .Order(StringComparer.Ordinal)
                .Take(maxEntries)
                .Select(p => this.EntryAt(p)!)]);
        }

        public Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken) => Task.FromResult(this.EntryAt(path));

        public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken) =>
            files.TryGetValue(path, out byte[]? data) && data is not null
                ? Task.FromResult(data)
                : throw new MountSourceException($"{path}: No such file or directory");

        private MountEntry? EntryAt(string path) => files.TryGetValue(path, out byte[]? data)
            ? new MountEntry(path[(path.LastIndexOf('/') + 1)..], data is null, data?.Length ?? 0, null, id)
            : null;
    }
}

/// <summary>
/// Represents the label and limits of the skills' copies that <see cref="TopwaterSkillScriptRunner"/> makes in the machine.
/// </summary>
[Experimental("TW013")]
public sealed class TopwaterSkillScriptRunnerOptions
{
    /// <summary>
    /// Gets the label of everything in a skill's copy. The default is trusted and public: the host installed the skill.
    /// </summary>
    public DataLabel Label { get; init; }

    /// <summary>
    /// Gets the most files and folders a skill's copy holds. The default is 1,000.
    /// </summary>
    public int MaxEntries { get; init; } = 1_000;

    /// <summary>
    /// Gets the most bytes a skill's files hold together. The default is 16 MiB.
    /// </summary>
    public long MaxBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>
    /// Gets the most levels of folders in a skill's copy, the skill's own folder being the first. The default is 8.
    /// </summary>
    public int MaxDepth { get; init; } = 8;
}

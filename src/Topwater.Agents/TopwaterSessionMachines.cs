// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Topwater.Agents;

/// <summary>
/// Gives each Agent Framework <see cref="AgentSession"/> its own Topwater machine, saved after every call and found again
/// when the session is serialized and deserialized or a workflow is restored from a checkpoint.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AsAIFunction"/> is a shell tool that runs each command in the machine of the session the agent is running
/// (<see cref="AIAgent.CurrentRunContext"/>). A session's first call creates its machine from the template
/// (<see cref="TopwaterSessionMachinesOptions.CreateOptions"/> and <see cref="TopwaterSessionMachinesOptions.Configure"/>)
/// and writes a random machine id, signed with HMAC-SHA256 over the id and the owner
/// (<see cref="TopwaterSessionMachinesOptions.Owner"/>), to the session's <see cref="AgentSession.StateBag"/>. Nothing else
/// goes into the session: the machine itself is saved to the <see cref="IShellStore"/> after every call.
/// </para>
/// <para>
/// A session object keeps its machine in memory while it lives. A deserialized session is a new object: its first call
/// loads the saved machine, under the template's limits, into a new shell made from the template, so live mounts are
/// attached again from the template and their staged changes come back as pending changes. An id that is missing from the
/// store, not signed with this key, or signed for another owner never loads anything: the session gets a fresh machine
/// and a warning is logged. A saved machine that is there but can't be loaded is set aside (a <see cref="FileShellStore"/>
/// renames it <c>.topwater.bad</c>) and the session gets a fresh machine under a new id; a store that can't be read at all
/// fails the call. A live session object asked for by another owner than its own is refused.
/// </para>
/// <para>
/// The store keeps one machine per session, the latest: an older copy of the session's JSON, or a workflow restored to
/// an earlier checkpoint, gets the machine as the last call left it, not as it was then.
/// </para>
/// <para>
/// Calls on one session object run one at a time; a program or <see cref="TopwaterSessionMachinesOptions.Configure"/> that
/// calls back into the same session waits forever. Two objects deserialized from the same session JSON have a machine
/// each, and the one saved last is what the store keeps.
/// </para>
/// </remarks>
[Experimental("TW014")]
public sealed partial class TopwaterSessionMachines
{
    /// <summary>
    /// The <see cref="AgentSession.StateBag"/> key under which a session keeps its machine id.
    /// </summary>
    public const string StateKey = "topwater.machine";

    /// <summary>
    /// The name of the file, in the directory given to <see cref="TopwaterSessionMachines(string, TopwaterSessionMachinesOptions?)"/>,
    /// that holds the key the machine ids are signed with.
    /// </summary>
    public const string KeyFileName = "session-machines.key";

    private const int KeyLength = 32;

    // Strict, so two owners differing only in broken UTF-16 can't encode to the same bytes.
    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IShellStore _store;
    private readonly byte[] _key;
    private readonly TopwaterSessionMachinesOptions _options;
    private readonly ILogger _logger;
    private readonly ConditionalWeakTable<AgentSession, Machine> _machines = new();
    private long _lastPrune = DateTime.MinValue.Ticks;

    /// <summary>
    /// Initializes a new instance of the <see cref="TopwaterSessionMachines"/> class that saves the machines as files in a
    /// directory, with a <see cref="FileShellStore"/>, and signs their ids with a key kept in the same directory.
    /// </summary>
    /// <param name="directory">
    /// The directory for the saved machines and <see cref="KeyFileName"/>; created readable and writable by its owner only.
    /// The key is made on first use. Anyone who can read the directory can read every machine and sign ids.
    /// </param>
    /// <param name="options">The machines' template and owner, or <see langword="null"/> for the defaults.</param>
    /// <exception cref="InvalidOperationException">
    /// The directory cannot be written, others may write it, or its key file is not 32 bytes long.
    /// </exception>
    public TopwaterSessionMachines(string directory, TopwaterSessionMachinesOptions? options = null)
        : this(new FileShellStore(directory), options)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TopwaterSessionMachines"/> class over a store of your own.
    /// </summary>
    /// <param name="store">
    /// The store for the saved machines. Write access to it is write access to every session's machine and to their staged
    /// mount changes; see <see cref="IShellStore"/>.
    /// </param>
    /// <param name="key">
    /// The secret the machine ids are signed with, at least 32 bytes. Keep it the same across restarts and on every host
    /// that serves the same sessions; with another key, every session starts a fresh machine.
    /// </param>
    /// <param name="options">The machines' template and owner, or <see langword="null"/> for the defaults.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> or <paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is shorter than 32 bytes.</exception>
    public TopwaterSessionMachines(IShellStore store, byte[] key, TopwaterSessionMachinesOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < KeyLength)
        {
            throw new ArgumentException($"the key must be at least {KeyLength} bytes", nameof(key));
        }

        this._store = store;
        this._key = (byte[])key.Clone();
        this._options = options ?? new TopwaterSessionMachinesOptions();
        this._logger = this._options.Logger ?? NullLogger.Instance;
    }

    private TopwaterSessionMachines(FileShellStore store, TopwaterSessionMachinesOptions? options)
        : this(store, LoadOrCreateKey(store.Directory), options)
    {
    }

    /// <summary>
    /// Builds the shell tool: one string parameter, <c>command</c>, run in the machine of the session the agent is running,
    /// with the result as <see cref="Microsoft.Agents.AI.Tools.Shell.ShellResult.FormatForModel"/> gives it (as
    /// <see cref="TopwaterShellExecutor.AsAIFunction"/>). The machine is saved after the command; if that fails, the error is
    /// logged and the result says so.
    /// </summary>
    /// <param name="name">The function name the model sees.</param>
    /// <param name="description">
    /// The function description the model sees; by default <see cref="BashTool.DescriptionFor"/> of a shell made with
    /// <see cref="TopwaterSessionMachinesOptions.CreateOptions"/>. If <see cref="TopwaterSessionMachinesOptions.Configure"/>
    /// mounts folders or registers programs, pass <c>BashTool.DescriptionFor</c> of a shell set up the same way.
    /// </param>
    /// <param name="requireApproval">
    /// When <see langword="true"/> (the default), wraps the function in <see cref="ApprovalRequiredAIFunction"/>, as the
    /// framework's shell tool does. Nothing the command does reaches the host, so you can pass <see langword="false"/>.
    /// </param>
    /// <returns>An <see cref="AIFunction"/> that runs the model's command in the session's machine.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    /// <remarks>Invoked outside an agent run, the function throws <see cref="InvalidOperationException"/>.</remarks>
    public AIFunction AsAIFunction(string name = "run_shell", string? description = null, bool requireApproval = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        AIFunction function = AIFunctionFactory.Create(
            ([Description("The bash command to run.")] string command, CancellationToken cancellationToken) => this.RunAsync(command, cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = description ?? BashTool.DescriptionFor(new Shell(this.NewOptions())),
            });

        return requireApproval ? new ApprovalRequiredAIFunction(function) : function;
    }

    /// <summary>
    /// Gets a session's machine, creating or loading it as its first call would, so the host can put files in it or read
    /// what the agent left. Changes the host makes are saved with the session's next call or <see cref="SaveAsync"/>.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The session's shell.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is <see langword="null"/>.</exception>
    public async Task<Shell> GetShellAsync(AgentSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        Machine machine = this._machines.GetValue(session, _ => new Machine());
        await machine.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await this.ResolveAsync(machine, session, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            machine.Gate.Release();
        }
    }

    /// <summary>
    /// Saves a session's machine to the store now.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the machine is stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is <see langword="null"/>.</exception>
    /// <remarks>The store's own exceptions are not caught.</remarks>
    public async Task SaveAsync(AgentSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        Machine machine = this._machines.GetValue(session, _ => new Machine());
        await machine.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await this.ResolveAsync(machine, session, cancellationToken).ConfigureAwait(false);
            await this.SaveCoreAsync(machine, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            machine.Gate.Release();
        }
    }

    private async Task<string> RunAsync(string command, CancellationToken cancellationToken)
    {
        AgentSession session = AIAgent.CurrentRunContext?.Session
            ?? throw new InvalidOperationException("the session's shell tool runs only inside an agent run, which names the session");
        Machine machine = this._machines.GetValue(session, _ => new Machine());
        await machine.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Shell shell = await this.ResolveAsync(machine, session, cancellationToken).ConfigureAwait(false);
            string text = (await new TopwaterShellExecutor(shell).RunAsync(command, cancellationToken).ConfigureAwait(false)).FormatForModel();
            try
            {
                await this.SaveCoreAsync(machine, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                this._logger.LogError(e, "Topwater could not save a session's machine; the changes of this call may be lost");
                text += "\nwarning: the machine could not be saved after this command, so its changes may be lost if the session is resumed elsewhere";
            }

            return text;
        }
        finally
        {
            machine.Gate.Release();
        }
    }

    /// <summary>
    /// Finds the session's machine: in memory, else loaded from the store under a verified id, else new. Runs under the
    /// machine's gate.
    /// </summary>
    private async Task<Shell> ResolveAsync(Machine machine, AgentSession session, CancellationToken cancellationToken)
    {
        string owner = this._options.Owner is { } getOwner
            ? getOwner() ?? throw new InvalidOperationException("TopwaterSessionMachinesOptions.Owner returned null; it must name who the call is for")
            : string.Empty;
        if (machine.Shell is { } live)
        {
            if (machine.Owner != owner)
            {
                // A live session object brought to another owner's call: never hand over its machine.
                this._logger.LogWarning("A session's Topwater machine was asked for by another owner than the one it belongs to; the call is refused");
                throw new InvalidOperationException("this session's machine belongs to another owner");
            }

            return live;
        }

        Shell shell = await this.CreateAsync(cancellationToken).ConfigureAwait(false);
        string? id = null;
        if (ReadState(session) is { } value)
        {
            id = this.Verify(value, owner);
            if (id is null)
            {
                this._logger.LogWarning("A session's Topwater machine id is not signed for this owner with this host's key; the session gets a fresh machine");
            }
        }

        if (id is not null)
        {
            // A store that can't be read now (an I/O error, a timeout) fails the call, to be tried again; only a saved
            // machine that is there but can't be loaded is set aside for a fresh one.
            string key = StoreKey(id, owner);
            ShellSnapshot? snapshot = null;
            try
            {
                snapshot = await ShellStoreReader.ReadAsync(this._store, key, shell.Options, cancellationToken).ConfigureAwait(false);
                if (snapshot is null)
                {
                    this._logger.LogWarning("A session's Topwater machine is not in the store (never saved, or deleted); the session gets a fresh machine");
                }
                else
                {
                    shell.Restore(snapshot);
                    await this.PendStagedChangesAsync(shell, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is InvalidDataException || (snapshot is not null && e is ShellException or IOException))
            {
                // A new id, so the next save never writes over what was saved; the file store keeps it as .topwater.bad.
                this._logger.LogWarning(e, "A session's saved Topwater machine could not be loaded; it is set aside and the session gets a fresh machine");
                (this._store as FileShellStore)?.MoveAside(key);
                id = null;
                shell = await this.CreateAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        id ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        session.StateBag.SetValue(StateKey, $"{id}.{this.Sign(id, owner)}");
        machine.Key = StoreKey(id, owner);
        machine.Owner = owner;
        machine.Shell = shell;
        return shell;
    }

    private async Task<Shell> CreateAsync(CancellationToken cancellationToken)
    {
        var shell = new Shell(this.NewOptions());
        if (this._options.Configure is { } configure)
        {
            await configure(shell, cancellationToken).ConfigureAwait(false);
        }

        return shell;
    }

    private ShellOptions NewOptions() => this._options.CreateOptions?.Invoke() ?? new ShellOptions();

    /// <summary>
    /// Makes the staged changes a saved machine brought back pending again, as the MCP server does: the host's own store
    /// wrote them, and only the host applies them.
    /// </summary>
    private async Task PendStagedChangesAsync(Shell shell, CancellationToken cancellationToken)
    {
        foreach (var mount in shell.Mounts)
        {
            try
            {
                await shell.RefreshMountAsync(mount.Path, cancellationToken).ConfigureAwait(false);
                if (shell.SnapshotChanges(mount.Path).Count > 0)
                {
                    await shell.AcceptSnapshotChangesAsync(mount.Path, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                this._logger.LogWarning(e, "A restored Topwater machine's mount could not be refreshed; its saved changes stay held");
            }
        }
    }

    private async Task SaveCoreAsync(Machine machine, CancellationToken cancellationToken)
    {
        Shell shell = machine.Shell!;
        ShellSnapshot snapshot = await shell.RunGatedAsync(() => Task.FromResult(shell.Snapshot()), cancellationToken).ConfigureAwait(false);
        var buffer = new MemoryStream();
        await Task.Run(() => snapshot.Save(buffer), cancellationToken).ConfigureAwait(false);
        ReadOnlyMemory<byte> bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length); // a store may call write more than once
        await this._store.WriteAsync(machine.Key!, (s, ct) => s.WriteAsync(bytes, ct), cancellationToken).ConfigureAwait(false);

        long now = DateTime.UtcNow.Ticks, last = Interlocked.Read(ref this._lastPrune);
        if (this._store is FileShellStore files && now - last >= TimeSpan.TicksPerHour && Interlocked.CompareExchange(ref this._lastPrune, now, last) == last)
        {
            try
            {
                files.Prune(new DateTime(now, DateTimeKind.Utc));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                this._logger.LogWarning(e, "Topwater could not prune the saved session machines");
            }
        }
    }

    private static string? ReadState(AgentSession session)
    {
        try
        {
            return session.StateBag.TryGetValue(StateKey, out string? value) ? value : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return string.Empty; // Present but not a string: a bad id, not a missing one.
        }
    }

    /// <summary>
    /// Returns the id in a state value <c>&lt;id&gt;.&lt;mac&gt;</c> if its MAC is this key's over the id and the owner.
    /// </summary>
    private string? Verify(string value, string owner)
    {
        if (!StateValue().IsMatch(value))
        {
            return null;
        }

        string id = value[..32];
        byte[] expected = Convert.FromHexString(this.Sign(id, owner));
        return CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(value[33..])) ? id : null;
    }

    private string Sign(string id, string owner) =>
        Convert.ToHexString(HMACSHA256.HashData(this._key, Fields("topwater.session-machine.v1", id, owner))).ToLowerInvariant();

    /// <summary>
    /// The store key: the id and the owner hashed, so a store name reveals neither and differs per owner.
    /// </summary>
    private static string StoreKey(string id, string owner) => FileShellStore.KeyFor($"session:{id}:{owner}");

    private static byte[] Fields(params string[] fields)
    {
        using var data = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var field in fields)
        {
            var bytes = s_strictUtf8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            data.Write(length);
            data.Write(bytes);
        }

        return data.ToArray();
    }

    private static byte[] LoadOrCreateKey(string directory)
    {
        var path = Path.Combine(directory, KeyFileName);
        if (!File.Exists(path))
        {
            // Written whole to a temporary file, then moved into place without replacing: another process starting at the
            // same time, or a crash, never leaves a short key behind.
            var temp = Path.Combine(directory, $".{KeyFileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                byte[] key = RandomNumberGenerator.GetBytes(KeyLength);
                using (var file = new FileStream(path: temp, options))
                {
                    file.Write(key);
                    file.Flush(flushToDisk: true);
                }

                File.Move(temp, path, overwrite: false);
                return key;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another process made it just now: use its key.
            }
            finally
            {
                File.Delete(temp);
            }
        }

        byte[] existing = File.ReadAllBytes(path);
        return existing.Length == KeyLength
            ? existing
            : throw new InvalidOperationException($"{path} is not a {KeyLength}-byte key; delete it to start every session afresh");
    }

    [GeneratedRegex("^[0-9a-f]{32}\\.[0-9a-f]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex StateValue();

    private sealed class Machine
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public Shell? Shell { get; set; }

        public string? Key { get; set; }

        public string? Owner { get; set; }
    }
}

/// <summary>
/// Options for <see cref="TopwaterSessionMachines"/>: the template every session's machine is made from, and its owner.
/// </summary>
[Experimental("TW014")]
public sealed class TopwaterSessionMachinesOptions
{
    /// <summary>
    /// Gets or sets a function that makes the options of a new machine, called once per machine; by default
    /// <c>new ShellOptions()</c>. A saved machine is loaded under these options' limits, never the saved ones.
    /// </summary>
    public Func<ShellOptions>? CreateOptions { get; set; }

    /// <summary>
    /// Gets or sets a function that sets up each new shell before its first call, or before a saved machine is put back
    /// into it: mount folders, register programs, allow web access, or write starting files. Mounts are not saved; this
    /// attaches them again to a restored machine.
    /// </summary>
    public Func<Shell, CancellationToken, Task>? Configure { get; set; }

    /// <summary>
    /// Gets or sets a function that returns who the current call is for, such as the signed-in user's id, read from your
    /// own context; by default every session has the same owner. A session's machine id is signed for its owner, so a
    /// session's JSON brought to another owner's call opens a fresh machine, never the first owner's, and a live session
    /// object brought to another owner's call is refused. It is called on every call, and also from
    /// <see cref="TopwaterSessionMachines.GetShellAsync"/> and <see cref="TopwaterSessionMachines.SaveAsync"/>, so it must
    /// name the session's owner there too. Returning <see langword="null"/> fails the call.
    /// </summary>
    public Func<string>? Owner { get; set; }

    /// <summary>
    /// Gets or sets the logger for bad or missing machine ids, failed loads and failed saves. Set one: it is how a failed
    /// save after a call reaches you (the model is told in the call's result). By default nothing is logged.
    /// </summary>
    public ILogger? Logger { get; set; }
}

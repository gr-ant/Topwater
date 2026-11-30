// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Topwater.Mcp.Server;

/// <summary>
/// Holds the machines by principal: creates and loads them, caps them, evicts idle ones, saves them, and decides how many
/// calls may run at once from the memory budget (docs/mcp-server.md).
/// </summary>
/// <remarks>
/// Every decision about creating, evicting and saving is made under one lock; running a command, loading, saving and host
/// code never hold it.
/// </remarks>
internal sealed class MachineRegistry : IHostedService, IAsyncDisposable
{
    internal const string Busy = "server busy: too many commands are running; try again in a few seconds";
    internal const string AtCapacity = "server at capacity: no room for a new machine right now; try again later";
    internal const string NotReady = "server error: this machine could not be prepared; try again shortly";
    internal const string ApprovalsFull = "not asked: too many approvals are already waiting on this server";
    internal const string ResetLine = "[this machine was reset: it was idle too long (or the server restarted), so earlier files and variables are gone]";

    // shortcut: remembers at most this many evicted principals for the reset line, then starts over; a bigger server would
    // need the store to answer it.
    private const int MaxRemembered = 100_000;

    private readonly TopwaterServerOptions _options;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _retiring = new(StringComparer.Ordinal);
    private readonly HashSet<string> _evicted = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    // Reading a saved machine buffers its file and then holds it twice while it loads; that memory is outside the
    // accounting, so few loads run at once.
    private readonly SemaphoreSlim _reads = new(2, 2);
    private TaskCompletionSource _slotFreed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _running;
    private int _approving;
    private bool _braked;
    private DateTime _lastPrune = DateTime.MinValue;
    private Task? _loop;

    public MachineRegistry(TopwaterServerOptions options, ILogger<MachineRegistry> logger)
    {
        this._options = options;
        this._logger = logger;
        this.BudgetBytes = options.MemoryBudgetBytes ?? DefaultBudget();
    }

    /// <summary>
    /// Gets the memory the machines may use together.
    /// </summary>
    internal long BudgetBytes { get; }

    /// <summary>
    /// Gets or sets how often idle machines and real memory are checked (15 seconds; shorter in tests).
    /// </summary>
    internal TimeSpan LoopPeriod { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets how many times a machine was built (created or loaded), for tests.
    /// </summary>
    internal int Loads => Volatile.Read(ref this._loads);

    private int _loads;

    internal int Count
    {
        get
        {
            lock (this._lock)
            {
                return this._entries.Count;
            }
        }
    }

    private static long DefaultBudget()
    {
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return total > 0 ? total / 10 * 7 : 4L << 30;
    }

    /// <summary>
    /// Represents one principal's machine, from the moment its first call is admitted.
    /// </summary>
    private sealed class Entry(string principal)
    {
        public string Principal { get; } = principal;
        public string Key { get; } = FileShellStore.KeyFor(principal);
        public TaskCompletionSource<TopwaterMachine> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TopwaterMachine? Machine;
        public ShellOptions? Options;
        public int Active;               // calls waiting or running
        public DateTime LastUsed;
        public bool Evicting;
        public bool ResetNote;           // the next call's output starts with the reset line
        public string? HostNotes;        // what the host changed since the last call (TopwaterMachines), under the gate
        public long Resident;            // Shell.AccountedBytes after the last call
        public long Worst;               // what its limits let it hold: files and strings, two bytes per character
        // Saving: the fields below change under the machine's gate, except the writer's, which change under the entry.
        public bool Dirty;
        public bool SaveScheduled;
        public DateTime LastSave;
        public ShellSnapshot? Pending;
        public long Pinned;              // what the snapshot being written holds
        public Task Writer = Task.CompletedTask;
    }

    /// <summary>
    /// Runs one command on the principal's machine and returns the tool text, or a refusal for the model.
    /// </summary>
    public async Task<(string Text, bool IsError)> CallAsync(string principal, ClaimsPrincipal user, string command, CancellationToken cancellationToken)
    {
        Entry? entry = null;
        ShellOptions? options = null;
        bool created = false;
        while (entry is null)
        {
            lock (this._lock)
            {
                if (this._entries.TryGetValue(principal, out var found))
                {
                    if (found.Active >= this._options.MaxQueuedCallsPerMachine)
                    {
                        return ($"this machine is already running {found.Active} commands; wait for them to finish", true);
                    }

                    found.Active++;
                    found.LastUsed = DateTime.UtcNow;
                    entry = found;
                }
                else if (options is not null)
                {
                    if (!this.Admit(options))
                    {
                        return (AtCapacity, true);
                    }

                    entry = new Entry(principal) { Active = 1, LastUsed = DateTime.UtcNow, Options = options, Worst = Worst(options) };
                    this._entries[principal] = entry;
                    created = true;
                }
            }

            if (entry is null)
            {
                // Host code runs outside the lock; the entry is looked up again after it.
                try
                {
                    options = this.OptionsFor(principal);
                }
                catch (Exception e)
                {
                    this.Report(null, e);
                    return (NotReady, true);
                }
            }
        }

        try
        {
            if (created)
            {
                _ = Task.Run(() => this.LoadAsync(entry, user));
            }

            TopwaterMachine machine;
            try
            {
                machine = await entry.Ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Setup that ran out of time fails with a cancellation too; only the caller's own going away is not a refusal.
                return (NotReady, true);
            }

            var shell = machine.Shell;
            return await shell.RunGatedAsync(async () =>
            {
                if (!await this.TakeSlotAsync(cancellationToken).ConfigureAwait(false))
                {
                    return (Busy, true);
                }

                string text;
                try
                {
                    text = (await shell.RunAsync(command, cancellationToken).ConfigureAwait(false)).ToShownText();
                }
                finally
                {
                    this.ReleaseSlot();
                    entry.Resident = shell.AccountedBytes;
                    this.MarkDirty(entry);
                }

                if (entry.HostNotes is { } notes)
                {
                    entry.HostNotes = null;
                    text = notes + text;
                }

                if (entry.ResetNote)
                {
                    entry.ResetNote = false;
                    text = ResetLine + "\n" + text;
                }

                return (text, false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (this._lock)
            {
                entry.Active--;
                entry.LastUsed = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// Runs host work on the principal's machine when it is loaded, under its call lock and audited, then notes
    /// <paramref name="note"/> for its next call and schedules a save (see <see cref="TopwaterMachines"/>).
    /// </summary>
    /// <returns><see langword="false"/> when the principal has no loaded machine.</returns>
    public async Task<bool> ChangeAsync(string principal, string action, string? note, Func<TopwaterMachine, CancellationToken, Task> change, CancellationToken cancellationToken)
    {
        Entry? entry;
        lock (this._lock)
        {
            if (!this._entries.TryGetValue(principal, out entry) || entry.Machine is null || entry.Evicting)
            {
                return false;
            }

            entry.Active++;   // Kept from eviction while the change runs.
        }

        try
        {
            var machine = entry.Machine;
            await machine.Shell.RunAuditedAsync("host_mount", action, async () =>
            {
                await change(machine, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(note))
                {
                    entry.HostNotes += note.TrimEnd('\n') + "\n";
                }

                entry.Resident = machine.Shell.AccountedBytes;
                this.MarkDirty(entry);
                return "";
            }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            lock (this._lock)
            {
                entry.Active--;
            }
        }
    }

    private ShellOptions OptionsFor(string principal)
    {
        var options = this._options.CreateOptions?.Invoke(principal) ?? new ShellOptions
        {
            MaxFileSystemBytes = 32L << 20,
            MaxStringBytes = 8L << 20,
            MaxCallDuration = TimeSpan.FromSeconds(60),
            MaxExtractBytes = 32L << 20,
        };
        if (options.FileSystem is not null)
        {
            // Every machine would share that one file system, and with it each other's files.
            throw new InvalidOperationException("CreateOptions must not set ShellOptions.FileSystem: machines would share it; add starting files in ConfigureMachine");
        }

        if (options.EffectApprover is { } approver)
        {
            options = options.WithApprover(this.Bounded(approver));
        }

        return options.OnHostError is null ? options.WithHostError(e => this._logger.LogError(e, "Topwater host error")) : options;
    }

    /// <summary>
    /// Wraps the host's approver so that calls waiting for an answer hold at most half the call slots (at least one): a call
    /// keeps its slot while it waits, up to <see cref="ShellOptions.MaxApprovalWait"/>, and callers whose approvals never
    /// come back must not leave none for everyone else. Past that share the effect is refused without asking.
    /// </summary>
    private EffectApprover Bounded(EffectApprover approver) => async (request, cancellationToken) =>
    {
        lock (this._lock)
        {
            if (this._approving >= Math.Max(1, this.AllowedCalls() / 2))
            {
                return new EffectDecision(false, ApprovalsFull);
            }

            this._approving++;
        }

        try
        {
            return await approver(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (this._lock)
            {
                this._approving--;
            }
        }
    };

    /// <summary>
    /// Decides, under the lock, whether a new machine fits, evicting idle machines (least recently used first) to make
    /// room. Nothing is evicted when even that would not make room.
    /// </summary>
    private bool Admit(ShellOptions options)
    {
        long need = Worst(options) + this._options.CallReserveBytes;
        int count = this._entries.Count;
        long committed = this.CommittedBytes();
        var victims = new List<Entry>();
        foreach (var e in this._entries.Values.Where(e => e.Active == 0 && e.Machine is not null && !e.Evicting).OrderBy(e => e.LastUsed))
        {
            if (count < this._options.MaxMachines && committed + need <= this.BudgetBytes)
            {
                break;
            }

            victims.Add(e);
            count--;
            committed -= Math.Max(e.Resident, e.Worst) + Volatile.Read(ref e.Pinned);
        }

        if (count >= this._options.MaxMachines || committed + need > this.BudgetBytes)
        {
            return false;
        }

        foreach (var victim in victims)
        {
            this.Retire(victim);
        }

        return true;
    }

    private static long Worst(ShellOptions options) => 2 * (options.MaxFileSystemBytes + options.MaxStringBytes);

    /// <summary>
    /// Gets the memory the machines may hold between calls: each at its limits (or more, if the host wrote past them),
    /// plus the snapshots being written.
    /// </summary>
    /// <remarks>
    /// Counting each machine at what it holds now (the first design) admitted all 16 hostile users of the memory test under
    /// a 1 GB heap, and once they filled their machines calls failed with OutOfMemoryException. At their limits, 6 fit.
    /// </remarks>
    private long CommittedBytes() => this._entries.Values.Sum(e => Math.Max(e.Resident, e.Worst) + Volatile.Read(ref e.Pinned));

    /// <summary>
    /// Removes an idle machine at once (under the lock), then saves it and runs its end handlers in the background. A new
    /// call for the same principal waits for that before it loads.
    /// </summary>
    private void Retire(Entry entry)
    {
        this._entries.Remove(entry.Principal);
        this.Remember(entry.Principal);
        var before = this._retiring.GetValueOrDefault(entry.Principal) ?? Task.CompletedTask;
        var task = Task.Run(async () =>
        {
            await before.ConfigureAwait(false);
            await this.SaveNowAsync(entry, CancellationToken.None).ConfigureAwait(false);
            await this.EndAsync(entry).ConfigureAwait(false);
        });
        this._retiring[entry.Principal] = task;
        _ = task.ContinueWith(t =>
        {
            lock (this._lock)
            {
                if (this._retiring.TryGetValue(entry.Principal, out var current) && current == t)
                {
                    this._retiring.Remove(entry.Principal);
                }
            }
        }, TaskScheduler.Default);
    }

    private void Remember(string principal)
    {
        if (this._evicted.Count >= MaxRemembered)
        {
            this._evicted.Clear();
        }

        this._evicted.Add(principal);
    }

    /// <summary>
    /// Builds the machine: waits for an earlier one of the same principal to be saved, reads the store, runs the host's
    /// setup, then restores the saved files.
    /// </summary>
    private async Task LoadAsync(Entry entry, ClaimsPrincipal user)
    {
        Interlocked.Increment(ref this._loads);
        var options = entry.Options!;
        try
        {
            Task before;
            bool known;
            lock (this._lock)
            {
                before = this._retiring.GetValueOrDefault(entry.Principal) ?? Task.CompletedTask;
                known = this._evicted.Contains(entry.Principal);
            }

            await before.ConfigureAwait(false);

            ShellSnapshot? snapshot = null;
            bool reset = known, bad = false;
            if (this._options.Store is { } store)
            {
                try
                {
                    await this._reads.WaitAsync(this._stopping.Token).ConfigureAwait(false);
                    try
                    {
                        snapshot = await ShellStoreReader.ReadAsync(store, entry.Key, options, this._stopping.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        this._reads.Release();
                    }
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException)
                {
                    // Only a saved machine that is there but cannot be loaded is set aside. A store that cannot be read now
                    // fails the load (the outer catch), so a fresh machine is never saved over what is still there.
                    this.Report(options, e);
                    (store as FileShellStore)?.MoveAside(entry.Key);
                    bad = true;
                }

                reset = bad || (known && snapshot is null);
            }

            var shell = new Shell(options);
            var machine = new TopwaterMachine(shell, user, entry.Principal, snapshot is not null);
            if (this._options.ConfigureMachine is { } configure)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(this._stopping.Token);
                timeout.CancelAfter(this._options.ConfigureTimeout);
                await configure(machine, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            }

            if (snapshot is not null)
            {
                try
                {
                    shell.Restore(snapshot);
                }
                catch (Exception e) when (e is InvalidDataException or ShellException or IOException)
                {
                    this.Report(options, e);
                    (this._options.Store as FileShellStore)?.MoveAside(entry.Key);
                    reset = true;
                }

                // The server's own store wrote these changes, so they become pending changes again. They are applied only
                // by the host. A mount whose source cannot be listed now keeps them held, and they are saved as they are.
                foreach (var mount in reset ? [] : shell.Mounts)
                {
                    try
                    {
                        await shell.RefreshMountAsync(mount.Path, this._stopping.Token).ConfigureAwait(false);
                        if (shell.SnapshotChanges(mount.Path).Count > 0)
                        {
                            await shell.AcceptSnapshotChangesAsync(mount.Path, this._stopping.Token).ConfigureAwait(false);
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        this.Report(options, e);
                    }
                }
            }

            entry.Machine = machine;
            entry.ResetNote = reset;
            entry.Resident = shell.AccountedBytes;
            entry.LastSave = DateTime.UtcNow;
            entry.Ready.SetResult(machine);
        }
        catch (Exception e)
        {
            this.Report(options, e);
            lock (this._lock)
            {
                if (this._entries.TryGetValue(entry.Principal, out var current) && current == entry)
                {
                    this._entries.Remove(entry.Principal);
                }
            }

            entry.Ready.TrySetException(e);
            _ = entry.Ready.Task.Exception;   // observed: every waiter gets the refusal instead
        }
    }

    /// <summary>
    /// Records, under the machine's gate, that it changed, and schedules a save no sooner than
    /// <see cref="TopwaterServerOptions.SaveInterval"/> after the last.
    /// </summary>
    private void MarkDirty(Entry entry)
    {
        if (this._options.Store is null)
        {
            return;
        }

        entry.Dirty = true;
        if (!entry.SaveScheduled)
        {
            entry.SaveScheduled = true;
            var delay = entry.LastSave + this._options.SaveInterval - DateTime.UtcNow;
            // Without the call's context: it holds the machine's gate, and a save that inherited it would skip the queue.
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(() => this.SaveLaterAsync(entry, delay < TimeSpan.Zero ? TimeSpan.Zero : delay));
            }
        }
    }

    private async Task SaveLaterAsync(Entry entry, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, this._stopping.Token).ConfigureAwait(false);
            await this.SaveNowAsync(entry, this._stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown saves every machine itself.
        }
    }

    /// <summary>
    /// Takes a snapshot under the machine's gate if it changed, hands it to the machine's one writer, and waits until the
    /// writer has stored the newest snapshot.
    /// </summary>
    private async Task SaveNowAsync(Entry entry, CancellationToken cancellationToken)
    {
        if (this._options.Store is null || entry.Machine is not { } machine)
        {
            return;
        }

        await machine.Shell.RunGatedAsync(() =>
        {
            entry.SaveScheduled = false;
            if (entry.Dirty)
            {
                entry.Dirty = false;
                entry.LastSave = DateTime.UtcNow;
                this.Enqueue(entry, machine.Shell.Snapshot(), machine.Shell.AccountedBytes);
            }

            return Task.FromResult(0);
        }, cancellationToken).ConfigureAwait(false);
        Task writer;
        lock (entry)
        {
            writer = entry.Writer;
        }

        await writer.ConfigureAwait(false);
    }

    /// <summary>
    /// Gives the writer a newer snapshot, replacing one still waiting, and starts the writer if it is not running.
    /// </summary>
    private void Enqueue(Entry entry, ShellSnapshot snapshot, long bytes)
    {
        lock (entry)
        {
            entry.Pending = snapshot;
            Volatile.Write(ref entry.Pinned, bytes);
            if (entry.Writer.IsCompleted)
            {
                entry.Writer = Task.Run(() => this.WriteAllAsync(entry));
            }
        }
    }

    private async Task WriteAllAsync(Entry entry)
    {
        var store = this._options.Store!;
        while (true)
        {
            ShellSnapshot? snapshot;
            lock (entry)
            {
                snapshot = entry.Pending;
                entry.Pending = null;
                if (snapshot is null)
                {
                    Volatile.Write(ref entry.Pinned, 0);
                    return;
                }
            }

            try
            {
                var buffer = new MemoryStream();
                await Task.Run(() => snapshot.Save(buffer)).ConfigureAwait(false);
                buffer.Position = 0;
                await store.WriteAsync(entry.Key, (s, ct) => new ValueTask(buffer.CopyToAsync(s, ct)), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                this.Report(entry.Options, e);
            }
        }
    }

    /// <summary>
    /// Runs the machine's end handlers, each bounded by <see cref="TopwaterServerOptions.ConfigureTimeout"/>.
    /// </summary>
    private async Task EndAsync(Entry entry)
    {
        if (entry.Machine is not { } machine)
        {
            return;
        }

        foreach (var handler in machine.EndHandlers())
        {
            using var timeout = new CancellationTokenSource(this._options.ConfigureTimeout);
            try
            {
                await handler(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                this.Report(entry.Options, e);
            }
        }
    }

    /// <summary>
    /// Saves and drops an idle machine. A call that arrived meanwhile keeps it: it is dropped only if no call is waiting or
    /// running and nothing changed since the save.
    /// </summary>
    private async Task EvictIdleAsync(Entry entry)
    {
        try
        {
            await this.SaveNowAsync(entry, this._stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        Task? end = null;
        lock (this._lock)
        {
            entry.Evicting = false;
            if (entry.Active == 0 && !entry.Dirty && this._entries.TryGetValue(entry.Principal, out var current) && current == entry)
            {
                this._entries.Remove(entry.Principal);
                this.Remember(entry.Principal);
                end = Task.Run(() => this.EndAsync(entry));
                this._retiring[entry.Principal] = end;
            }
        }

        if (end is not null)
        {
            await end.ConfigureAwait(false);
            lock (this._lock)
            {
                if (this._retiring.TryGetValue(entry.Principal, out var current) && current == end)
                {
                    this._retiring.Remove(entry.Principal);
                }
            }
        }
    }

    private int AllowedCalls()
    {
        if (this._braked)
        {
            return 1;
        }

        long free = this.BudgetBytes - this.CommittedBytes();
        return (int)Math.Clamp(free / Math.Max(1, this._options.CallReserveBytes), 1, int.MaxValue);
    }

    private async Task<bool> TakeSlotAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + this._options.CallSlotWait;
        while (true)
        {
            Task freed;
            lock (this._lock)
            {
                if (this._running < this.AllowedCalls())
                {
                    this._running++;
                    return true;
                }

                freed = this._slotFreed.Task;
            }

            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                return false;
            }

            try
            {
                await freed.WaitAsync(left, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }
    }

    private void ReleaseSlot()
    {
        TaskCompletionSource freed;
        lock (this._lock)
        {
            this._running--;
            freed = this._slotFreed;
            this._slotFreed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        freed.SetResult();
    }

    /// <summary>
    /// Evicts machines idle past <see cref="TopwaterServerOptions.IdleTimeout"/>, applies the brake on real memory, and
    /// prunes the store once an hour.
    /// </summary>
    internal async Task TickAsync()
    {
        var now = DateTime.UtcNow;
        List<Entry> idle;
        lock (this._lock)
        {
            idle = [.. this._entries.Values.Where(e => e.Active == 0 && e.Machine is not null && !e.Evicting && now - e.LastUsed >= this._options.IdleTimeout)];
            foreach (var e in idle)
            {
                e.Evicting = true;
            }
        }

        await Task.WhenAll(idle.Select(this.EvictIdleAsync)).ConfigureAwait(false);

        // The accounting above is an estimate; this reads what the garbage collector last found.
        long heap = GC.GetGCMemoryInfo().HeapSizeBytes;
        lock (this._lock)
        {
            if (heap > this.BudgetBytes / 10 * 9)
            {
                this._braked = true;
                long freed = 0;
                foreach (var e in this._entries.Values.Where(e => e.Active == 0 && e.Machine is not null && !e.Evicting).OrderBy(e => e.LastUsed).ToList())
                {
                    if (heap - freed <= this.BudgetBytes / 10 * 8)
                    {
                        break;
                    }

                    freed += Math.Max(e.Resident, e.Worst);
                    this.Retire(e);
                }
            }
            else if (heap < this.BudgetBytes / 10 * 8)
            {
                this._braked = false;
            }
        }

        if (this._options.Store is FileShellStore files && now - this._lastPrune >= TimeSpan.FromHours(1))
        {
            this._lastPrune = now;
            try
            {
                files.Prune(now);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                this.Report(null, e);
            }
        }
    }

    private async Task LoopAsync()
    {
        while (!this._stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(this.LoopPeriod, this._stopping.Token).ConfigureAwait(false);
                await this.TickAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                this.Report(null, e);
            }
        }
    }

    /// <summary>
    /// Hands a failure of the server's own work (setup, store) to the machine's <see cref="ShellOptions.OnHostError"/>, or to
    /// the log. The model only ever sees a refusal.
    /// </summary>
    private void Report(ShellOptions? options, Exception e)
    {
        try
        {
            if (options?.OnHostError is { } handler)
            {
                handler(e);
            }
            else
            {
                this._logger.LogError(e, "Topwater host error");
            }
        }
        catch (Exception)
        {
            // The host's handler must not change what the server does.
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        this._loop = Task.Run(this.LoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Saves every machine and runs its end handlers, within the host's shutdown time.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await this._stopping.CancelAsync().ConfigureAwait(false);
        List<Entry> all;
        lock (this._lock)
        {
            all = [.. this._entries.Values.Where(e => e.Machine is not null)];
            this._entries.Clear();
        }

        await Task.WhenAll(all.Select(async e =>
        {
            try
            {
                await this.SaveNowAsync(e, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            await this.EndAsync(e).ConfigureAwait(false);
        })).ConfigureAwait(false);
        if (this._loop is { } loop)
        {
            await loop.ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        // Not disposed: background saves may still read its token.
        this._stopping.Cancel();
        return default;
    }
}

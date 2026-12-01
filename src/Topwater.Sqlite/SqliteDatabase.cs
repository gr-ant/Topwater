// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SQLitePCL;

namespace Topwater.Sqlite;

/// <summary>
/// One SQLite connection whose databases are machine files held in memory: each file is loaded with
/// <c>sqlite3_deserialize</c> and written back with <c>sqlite3_serialize</c> when the connection closes, only if it changed.
/// </summary>
/// <remarks>
/// <para>
/// The connection uses SQLite's <c>memdb</c> VFS and keeps temporary data in memory, so SQLite itself never opens a host
/// file. Everything the SQL could reach beyond that is shut: the authorizer refuses attaching a file by name (the command
/// routes <c>ATTACH 'file' AS x</c> through the machine), <c>VACUUM INTO</c>, extension loading and the pragmas that touch
/// process-wide state; defensive mode is on and schemas are untrusted. The progress handler stops a statement when the
/// call's time runs out or SQLite's memory grows past the budget.
/// </para>
/// <para>
/// Reads and writes go through the machine's filesystem (<see cref="CommandContext.Fs"/>), so labels, mounts, approvals,
/// permissions and the disk cap apply to them as to any command. A crash or a time-out never leaves a half-written file:
/// the file is replaced whole, after the statements ended.
/// </para>
/// </remarks>
internal sealed class SqliteDatabase : IDisposable
{
    /// <summary>
    /// How much SQLite memory the sqlite3 runs of one tool call may hold beyond the files they loaded, in megabytes.
    /// </summary>
    internal const int MemoryBudgetMb = 256;

    /// <summary>
    /// How much SQLite memory the whole process may gain during one tool call's sqlite3 runs before they stop, in
    /// megabytes: a backstop for the memory the per-connection count can't see (sorting, large values in flight).
    /// </summary>
    internal const int BackstopMb = 1024;

    private const int ProgressInterval = 100, MemoryCheckEvery = 10;
    private const int MaxExprDepth = 200, MaxTriggerDepth = 100, MaxAttached = 10;
    private const string BundledLibrary = "e_sqlite3";

    // The pragmas sqlite3 accepts; any other (a provider's own, such as SQLCipher's cipher_*, or one that changes
    // process-wide state) is refused. Reporting pragmas, and those that take a table or index name, in any form:
    private static readonly HashSet<string> s_queryPragmas = new(StringComparer.OrdinalIgnoreCase)
    {
        "table_info", "table_xinfo", "table_list", "index_list", "index_info", "index_xinfo", "foreign_key_list",
        "foreign_key_check", "integrity_check", "quick_check", "optimize", "incremental_vacuum", "wal_checkpoint",
        "shrink_memory", "database_list", "collation_list", "function_list", "module_list", "pragma_list",
        "compile_options", "page_count", "freelist_count", "data_version", "schema_version", "stats", "temp_store",
        "trusted_schema", "cell_size_check", "writable_schema", "mmap_size", "soft_heap_limit", "hard_heap_limit",
        "threads", "journal_size_limit",
    };

    // ...and these settings, which change only this connection's own behaviour (the query forms that take no value are
    // the ones above). cache_size and journal_mode are checked further in Authorize.
    private static readonly HashSet<string> s_settablePragmas = new(StringComparer.OrdinalIgnoreCase)
    {
        "foreign_keys", "recursive_triggers", "case_sensitive_like", "defer_foreign_keys", "ignore_check_constraints",
        "legacy_alter_table", "reverse_unordered_selects", "automatic_index", "query_only", "synchronous", "auto_vacuum",
        "busy_timeout", "analysis_limit", "user_version", "application_id", "page_size", "secure_delete", "max_page_count",
        "encoding", "count_changes", "full_column_names", "short_column_names", "locking_mode", "cache_spill",
        "cache_size", "journal_mode",
    };

    private static readonly HashSet<string> s_journalModes = new(StringComparer.OrdinalIgnoreCase) { "delete", "truncate", "persist", "memory", "off" };

    private static readonly object s_init = new();
    private static bool s_ready;

    // the sqlite3 runs of the current tool call, innermost last (.shell can run sqlite3 inside sqlite3)
    private static readonly AsyncLocal<Run?> s_run = new();

    private readonly CommandContext _ctx;
    private readonly sqlite3 _db;
    private readonly Run _owner;
    private readonly bool _readOnly;
    private readonly List<DbFile> _files = [];
    private readonly HashSet<string> _detaching = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _peak = new(StringComparer.OrdinalIgnoreCase); // largest image size seen
    private int _progressCalls;
    private bool _deserializing; // sqlite3_deserialize runs an ATTACH of its own

    /// <summary>
    /// One sqlite3 command's run: the connection it has open now, inside the run that started it, if any. The memory
    /// budget covers every connection of the chain together, and its backstop is fixed when the outermost run starts.
    /// </summary>
    internal sealed class Run
    {
        private Run(Run? outer)
        {
            this.Outer = outer;
            this.GlobalCeiling = outer?.GlobalCeiling ?? raw.sqlite3_memory_used() + ((long)BackstopMb << 20);
        }

        internal Run? Outer { get; }

        internal long GlobalCeiling { get; }

        internal SqliteDatabase? Db { get; set; }

        /// <summary>
        /// Starts a run inside the current one (if any) and makes it current for this async flow.
        /// </summary>
        internal static Run Begin()
        {
            var run = new Run(s_run.Value);
            s_run.Value = run;
            return run;
        }
    }

    /// <summary>
    /// A machine file loaded into one schema of the connection.
    /// </summary>
    private sealed class DbFile(string schema, string path, byte[]? original, bool readOnly)
    {
        public string Schema { get; } = schema;
        public string Path { get; } = path;
        public byte[]? Original { get; set; } = original; // null: the file did not exist
        public bool ReadOnly { get; } = readOnly;
    }

    private SqliteDatabase(CommandContext ctx, sqlite3 db, Run owner, bool readOnly)
    {
        this._ctx = ctx;
        this._db = db;
        this._owner = owner;
        this._readOnly = readOnly;
    }

    /// <summary>
    /// Gets the raw connection.
    /// </summary>
    internal sqlite3 Handle => this._db;

    /// <summary>
    /// Gets the machine path of the main database, or <see langword="null"/> for one in memory.
    /// </summary>
    internal string? MainPath => this.PathOf("main");

    /// <summary>
    /// Gets why the authorizer last refused something, in words for the agent, or <see langword="null"/>.
    /// </summary>
    internal string? DenyReason { get; private set; }

    /// <summary>
    /// Gets why the progress handler stopped the last statement, or <see langword="null"/>.
    /// </summary>
    internal string? StopReason { get; private set; }

    /// <summary>
    /// Gets the machine path a schema was loaded from, or <see langword="null"/>.
    /// </summary>
    internal string? PathOf(string schema) => this._files.FirstOrDefault(f => string.Equals(f.Schema, schema, StringComparison.OrdinalIgnoreCase))?.Path;

    /// <summary>
    /// Gets whether a schema was loaded read-only.
    /// </summary>
    internal bool IsReadOnly(string schema) => this._files.Any(f => string.Equals(f.Schema, schema, StringComparison.OrdinalIgnoreCase) && f.ReadOnly);

    /// <summary>
    /// Sets the bundled SQLite provider once, unless the host already chose one, and checks that the provider in use is
    /// the bundled e_sqlite3: the lockdown is verified on that library only (another, such as SQLCipher, adds pragmas
    /// and functions that reach the host).
    /// </summary>
    /// <returns>An error message when sqlite3 can't run on this provider, else <see langword="null"/>.</returns>
    internal static string? EnsureLibrary()
    {
        lock (s_init)
        {
            if (!s_ready)
            {
                try
                {
                    raw.sqlite3_libversion_number();
                }
                catch (Exception)
                {
                    Batteries_V2.Init();
                }

                s_ready = true;
            }
        }

        string library = raw.GetNativeLibraryName();
        if (library != BundledLibrary)
        {
            return CommandSpec.Message("sqlite3", "otherProvider", ("provider", library));
        }

        return raw.sqlite3_libversion_number() < 3_037_000
            ? CommandSpec.Message("sqlite3", "libraryTooOld", ("version", raw.sqlite3_libversion().utf8_to_string()))
            : null;
    }

    /// <summary>
    /// Opens a connection on <paramref name="file"/>: a machine path, or <see langword="null"/>, <c>""</c> or
    /// <c>:memory:</c> for a database that lives only in memory.
    /// </summary>
    /// <returns>The connection, or <see langword="null"/> with <paramref name="error"/> set.</returns>
    internal static SqliteDatabase? Open(CommandContext ctx, Run run, string? file, bool readOnly, out string? error)
    {
        int rc = raw.sqlite3_open_v2("topwater", out var db, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE, "memdb");
        if (rc != raw.SQLITE_OK)
        {
            error = "Error: " + raw.sqlite3_errstr(rc).utf8_to_string();
            db.Dispose();
            return null;
        }

        var self = new SqliteDatabase(ctx, db, run, readOnly);
        if (self.LockDown() is { } failed)
        {
            error = CommandSpec.Message("sqlite3", "lockdownFailed", ("what", failed));
            self.Close(save: false);
            return null;
        }

        run.Db = self;
        if (file is null or "" or ":memory:")
        {
            error = null;
            return self;
        }

        if (!self.Load("main", file, readOnly, out error))
        {
            self.Close(save: false);
            return null;
        }

        return self;
    }

    /// <summary>
    /// Locks the connection down, then reads every setting back.
    /// </summary>
    /// <returns>What did not hold, or <see langword="null"/>.</returns>
    private string? LockDown()
    {
        var db = this._db;
        // the sqlite3 shell on Ubuntu accepts "text" as a string literal; agents rely on it (DQS)
        (int Op, int Value, string Name)[] configs =
        [
            (raw.SQLITE_DBCONFIG_DEFENSIVE, 1, "defensive mode"),
            (raw.SQLITE_DBCONFIG_TRUSTED_SCHEMA, 0, "trusted_schema"),
            (raw.SQLITE_DBCONFIG_ENABLE_LOAD_EXTENSION, 0, "extension loading"),
            (raw.SQLITE_DBCONFIG_ENABLE_FTS3_TOKENIZER, 0, "fts3_tokenizer"),
            (raw.SQLITE_DBCONFIG_DQS_DML, 1, "DQS_DML"),
            (raw.SQLITE_DBCONFIG_DQS_DDL, 1, "DQS_DDL"),
        ];
        foreach (var (op, value, name) in configs)
        {
            if (raw.sqlite3_db_config(db, op, value, out _) != raw.SQLITE_OK
                || raw.sqlite3_db_config(db, op, -1, out int now) != raw.SQLITE_OK || now != value)
            {
                return name;
            }
        }

        if (raw.sqlite3_enable_load_extension(db, 0) != raw.SQLITE_OK)
        {
            return "extension loading";
        }

        int maxValue = (int)Math.Min(this._ctx.Shell.Options.MaxStringBytes, int.MaxValue);
        (int Id, int Value)[] limits =
        [
            (raw.SQLITE_LIMIT_LENGTH, maxValue), (raw.SQLITE_LIMIT_SQL_LENGTH, maxValue), (raw.SQLITE_LIMIT_EXPR_DEPTH, MaxExprDepth),
            (raw.SQLITE_LIMIT_TRIGGER_DEPTH, MaxTriggerDepth), (raw.SQLITE_LIMIT_ATTACHED, MaxAttached), (raw.SQLITE_LIMIT_WORKER_THREADS, 0),
        ];
        foreach (var (id, value) in limits)
        {
            raw.sqlite3_limit(db, id, value);
            if (raw.sqlite3_limit(db, id, -1) > value)
            {
                return "limits";
            }
        }

        // the defaults of the sqlite3 shell, which this library's build changes; temporary data stays in memory
        if (raw.sqlite3_exec(db, "PRAGMA temp_store=MEMORY; PRAGMA foreign_keys=OFF; PRAGMA recursive_triggers=OFF; PRAGMA cell_size_check=ON;") != raw.SQLITE_OK
            || this.ScalarInt("PRAGMA temp_store") != 2 || this.ScalarInt("PRAGMA trusted_schema") != 0 || this.ScalarInt("PRAGMA cell_size_check") != 1)
        {
            return "temp_store";
        }

        if (raw.sqlite3_db_status(db, raw.SQLITE_DBSTATUS_CACHE_USED, out _, out _, 0) != raw.SQLITE_OK || raw.sqlite3_memory_used() <= 0)
        {
            return "memory accounting";
        }

        if (CompileOptionProblem() is { } option)
        {
            return option;
        }

        if (raw.sqlite3_set_authorizer(db, this.Authorize, null) != raw.SQLITE_OK)
        {
            return "authorizer";
        }

        raw.sqlite3_progress_handler(db, ProgressInterval, this.Progress, null);
        return null;
    }

    /// <summary>
    /// Checks how the library was built: a library named e_sqlite3 may still be a host's own build.
    /// </summary>
    /// <returns>The option that defeats the lockdown, or <see langword="null"/>.</returns>
    private static string? CompileOptionProblem()
    {
        for (int i = 0; raw.sqlite3_compileoption_get(i).utf8_to_string() is { } option; i++)
        {
            // TEMP_STORE=0 puts temporary data in files whatever the pragma says; the OMIT_ options remove the
            // authorizer, the progress handler or memdb, which the lockdown relies on
            if (option is "TEMP_STORE=0" or "OMIT_AUTHORIZATION" or "OMIT_PROGRESS_CALLBACK" or "OMIT_DESERIALIZE")
            {
                return "built with SQLITE_" + option;
            }
        }

        return raw.sqlite3_compileoption_get(0).utf8_to_string() is null ? "no compile options to check" : null;
    }

    private long? ScalarInt(string sql)
    {
        if (raw.sqlite3_prepare_v2(this._db, sql, out var stmt) != raw.SQLITE_OK)
        {
            stmt.Dispose();
            return null;
        }

        using (stmt)
        {
            return raw.sqlite3_step(stmt) == raw.SQLITE_ROW ? raw.sqlite3_column_int64(stmt, 0) : null;
        }
    }

    /// <summary>
    /// Gets the SQLite memory this connection holds: its page cache, schemas and statements, and the in-memory database
    /// files loaded into it. Memory SQLite uses while it sorts or builds a value is not included (the backstop covers it).
    /// </summary>
    private long OwnMemory()
    {
        long sum = 0;
        foreach (int op in new[] { raw.SQLITE_DBSTATUS_CACHE_USED, raw.SQLITE_DBSTATUS_SCHEMA_USED, raw.SQLITE_DBSTATUS_STMT_USED })
        {
            if (raw.sqlite3_db_status(this._db, op, out int current, out _, 0) == raw.SQLITE_OK)
            {
                sum += current;
            }
        }

        // every one of these schemas is a memdb image, so this reads its size without running SQL. A loaded file counts
        // only for what it grew beyond its original size: memdb keeps the original allocation when the image shrinks,
        // so shrinking it frees nothing to spend elsewhere
        foreach (string schema in this._files.Select(f => f.Schema).Append("main").Distinct(StringComparer.OrdinalIgnoreCase))
        {
            raw.sqlite3_serialize(this._db, schema, out long size, raw.SQLITE_SERIALIZE_NOCOPY);
            long loaded = this._files.Where(f => string.Equals(f.Schema, schema, StringComparison.OrdinalIgnoreCase)).Sum(f => (long)(f.Original?.Length ?? 0));
            long peak = Math.Max(size, this._peak.GetValueOrDefault(schema));
            this._peak[schema] = peak; // memdb keeps its largest allocation, so the image counts at the most it has held
            sum += Math.Max(0, peak - loaded);
        }

        return sum;
    }

    /// <summary>
    /// Checks the time and the memory budget; sets <see cref="StopReason"/> when either ran out.
    /// </summary>
    /// <returns><see langword="false"/> when the run must stop.</returns>
    internal bool Check(bool memory = true)
    {
        if (this._ctx.CancellationToken.IsCancellationRequested)
        {
            this.StopReason = CommandSpec.Message("sqlite3", "timeLimit");
            return false;
        }

        if (!memory)
        {
            return true;
        }

        // the budget is what this tool call's sqlite3 runs hold beyond the files they loaded, never "now plus a budget"
        long used = 0;
        for (var run = this._owner; run is not null; run = run.Outer)
        {
            if (run.Db is { } db && !db._db.IsInvalid)
            {
                used += db.OwnMemory();
            }
        }

        if (used > (long)MemoryBudgetMb << 20)
        {
            this.StopReason = CommandSpec.Message("sqlite3", "memoryLimit", ("limit", MemoryBudgetMb.ToString(CultureInfo.InvariantCulture)));
            return false;
        }

        if (raw.sqlite3_memory_used() > this._owner.GlobalCeiling)
        {
            this.StopReason = CommandSpec.Message("sqlite3", "backstopLimit", ("limit", BackstopMb.ToString(CultureInfo.InvariantCulture)));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Clears the reasons left by the last statement and saves the files a pending DETACH is about to drop.
    /// </summary>
    internal void BeforeStatement()
    {
        foreach (var schema in this._detaching)
        {
            if (this._files.FirstOrDefault(f => string.Equals(f.Schema, schema, StringComparison.OrdinalIgnoreCase)) is { } f)
            {
                this.Save(f);
            }
        }
    }

    /// <summary>
    /// Forgets the files whose schema a DETACH removed.
    /// </summary>
    internal void AfterStatement()
    {
        if (this._detaching.Count > 0)
        {
            var attached = this.Schemas().ToHashSet(StringComparer.OrdinalIgnoreCase);
            this._files.RemoveAll(f => !attached.Contains(f.Schema));
            foreach (var gone in this._peak.Keys.Where(k => !attached.Contains(k)).ToList())
            {
                this._peak.Remove(gone); // detaching frees the image
            }
            this._detaching.Clear();
        }
    }

    /// <summary>
    /// Clears the reasons before a statement is prepared.
    /// </summary>
    internal void ClearReasons()
    {
        this.DenyReason = null;
        this.StopReason = null;
        this._detaching.Clear();
    }

    /// <summary>
    /// Attaches a machine file as <paramref name="schema"/>: an empty in-memory schema, then the file's bytes into it.
    /// </summary>
    internal bool Attach(string file, string schema, out string? error)
    {
        int rc = raw.sqlite3_exec(this._db, "ATTACH ':memory:' AS " + SqliteText.QuoteIdentifier(schema), out string err);
        if (rc != raw.SQLITE_OK)
        {
            error = err;
            return false;
        }

        if (!this.Load(schema, file, this._readOnly, out error))
        {
            raw.sqlite3_exec(this._db, "DETACH " + SqliteText.QuoteIdentifier(schema));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Gets the names of the attached schemas, main first.
    /// </summary>
    internal List<string> Schemas()
    {
        var names = new List<string>();
        raw.sqlite3_prepare_v2(this._db, "SELECT name FROM pragma_database_list ORDER BY seq", out var stmt);
        using (stmt)
        {
            while (raw.sqlite3_step(stmt) == raw.SQLITE_ROW)
            {
                names.Add(raw.sqlite3_column_text(stmt, 0).utf8_to_string());
            }
        }

        return names;
    }

    private bool Load(string schema, string file, bool readOnly, out string? error)
    {
        var fs = this._ctx.Fs;
        string path = this._ctx.ResolvePath(file);
        error = null;
        byte[]? bytes = null;
        try
        {
            if (fs.IsDirectory(path))
            {
                error = CommandSpec.Message("sqlite3", "cannotOpenDatabase", ("file", file));
                return false;
            }

            if (fs.Exists(path))
            {
                bytes = fs.ReadAllBytes(path);
                readOnly |= !fs.CanWrite(path);
            }
            else if (readOnly || !fs.IsDirectory(VirtualFileSystem.GetParent(path)) || !fs.CanWrite(VirtualFileSystem.GetParent(path)))
            {
                error = CommandSpec.Message("sqlite3", "cannotOpenDatabase", ("file", file));
                return false;
            }
        }
        catch (ShellException)
        {
            error = CommandSpec.Message("sqlite3", "cannotOpenDatabase", ("file", file));
            return false;
        }

        // always a memdb image, even for a new file, so that its size can be read without running SQL (OwnMemory)
        {
            int length = bytes?.Length ?? 0;
            IntPtr buffer = raw.sqlite3_malloc64(Math.Max(length, 1));
            if (buffer == IntPtr.Zero)
            {
                error = "Error: out of memory";
                return false;
            }

            if (length > 0)
            {
                Marshal.Copy(bytes!, 0, buffer, length);
            }

            int flags = raw.SQLITE_DESERIALIZE_FREEONCLOSE | raw.SQLITE_DESERIALIZE_RESIZEABLE | (readOnly ? raw.SQLITE_DESERIALIZE_READONLY : 0);
            this._deserializing = true;
            int rc = raw.sqlite3_deserialize(this._db, schema, buffer, length, Math.Max(length, 1), flags); // frees the buffer if it fails
            this._deserializing = false;
            if (rc != raw.SQLITE_OK)
            {
                error = "Error: " + raw.sqlite3_errmsg(this._db).utf8_to_string();
                return false;
            }
        }

        this._files.Add(new DbFile(schema, path, bytes, readOnly));
        this._peak[schema] = bytes?.Length ?? 0; // a new image: the old allocation was freed
        return true;
    }

    /// <summary>
    /// Returns a copy of a schema's database image (empty for a database that has no pages yet).
    /// </summary>
    internal byte[] Serialize(string schema)
    {
        IntPtr p = raw.sqlite3_serialize(this._db, schema, out long size, raw.SQLITE_SERIALIZE_NOCOPY);
        bool owned = false;
        if (p == IntPtr.Zero && size != 0)
        {
            p = raw.sqlite3_serialize(this._db, schema, out size, 0);
            owned = true;
        }

        if (p == IntPtr.Zero || size <= 0)
        {
            return [];
        }

        var bytes = new byte[size];
        Marshal.Copy(p, bytes, 0, (int)size);
        if (owned)
        {
            raw.sqlite3_free(p);
        }

        return bytes;
    }

    /// <summary>
    /// Writes every changed file back now (before <c>.shell</c> runs commands that may read them), keeping the
    /// connection open.
    /// </summary>
    internal void SaveAll()
    {
        if (raw.sqlite3_get_autocommit(this._db) == 0)
        {
            return; // an open transaction is not a state to show anyone yet
        }

        foreach (var f in this._files)
        {
            this.Save(f);
        }
    }

    /// <summary>
    /// Loads again the files that changed in the machine meanwhile (after <c>.shell</c>), when no transaction is open.
    /// </summary>
    internal void ReloadChanged()
    {
        if (raw.sqlite3_get_autocommit(this._db) == 0)
        {
            return;
        }

        foreach (var f in this._files.ToList())
        {
            byte[]? now = this._ctx.Fs.Exists(f.Path) && this._ctx.Fs.IsFile(f.Path) ? this._ctx.Fs.ReadAllBytes(f.Path) : null;
            if (now is not null && f.Original is not null && now.AsSpan().SequenceEqual(f.Original))
            {
                continue;
            }

            this._files.Remove(f);
            if (now is null || !this.Load(f.Schema, f.Path, f.ReadOnly, out _))
            {
                this._files.Add(f); // gone or unreadable: keep what this connection has
            }
        }
    }

    private void Save(DbFile f)
    {
        if (f.ReadOnly)
        {
            return;
        }

        var now = this.Serialize(f.Schema);
        if (f.Original is not null && now.AsSpan().SequenceEqual(f.Original))
        {
            return;
        }

        var fs = this._ctx.Fs;
        try
        {
            byte[]? current = fs.Exists(f.Path) && fs.IsFile(f.Path) ? fs.ReadAllBytes(f.Path) : null;
            bool same = f.Original is null ? current is null : current is not null && current.AsSpan().SequenceEqual(f.Original);
            if (!same)
            {
                this._ctx.Stderr.WriteLine(CommandSpec.Message("sqlite3", "changedMeanwhile", ("file", f.Path)));
                return;
            }

            fs.WriteAllBytes(f.Path, now);
            f.Original = now;
        }
        catch (ShellException e)
        {
            this._ctx.Stderr.WriteLine(CommandSpec.Message("sqlite3", "writeFailed", ("file", f.Path), ("reason", e.Message)));
        }
    }

    /// <summary>
    /// Rolls back an unfinished transaction (as closing the real shell does), saves the changed files when
    /// <paramref name="save"/> is set, and closes the connection.
    /// </summary>
    internal void Close(bool save = true)
    {
        if (this._db.IsInvalid)
        {
            return;
        }

        if (raw.sqlite3_get_autocommit(this._db) == 0)
        {
            raw.sqlite3_exec(this._db, "ROLLBACK");
        }

        if (save)
        {
            foreach (var f in this._files)
            {
                this.Save(f);
            }
        }

        raw.sqlite3_progress_handler(this._db, 0, null, null);
        raw.sqlite3_set_authorizer(this._db, (delegate_authorizer?)null, null);
        raw.sqlite3_close_v2(this._db);
        this._db.Dispose();
    }

    /// <inheritdoc/>
    public void Dispose() => this.Close();

    // ---- callbacks: called from native code, so they never throw ----

    private int Authorize(object userData, int action, utf8z arg1, utf8z arg2, utf8z dbName, utf8z trigger)
    {
        try
        {
            switch (action)
            {
                case raw.SQLITE_ATTACH:
                    // null: a name computed at run time, which could be anything
                    string? file = arg1.utf8_to_string();
                    if (file is "" or ":memory:" || this._deserializing)
                    {
                        return raw.SQLITE_OK; // in memory: what VACUUM uses, and ATTACH ':memory:'
                    }

                    return this.Deny(CommandSpec.Message("sqlite3", "denied", ("what", "attaching a database this way"),
                        ("hint", "; use ATTACH 'file' AS name with the file name as a plain string, or .save FILE instead of VACUUM INTO")));
                case raw.SQLITE_DETACH:
                    this._detaching.Add(arg1.utf8_to_string() ?? "");
                    return raw.SQLITE_OK;
                case raw.SQLITE_PRAGMA:
                    string pragma = arg1.utf8_to_string() ?? "";
                    return PragmaAllowed(pragma, arg2.utf8_to_string())
                        ? raw.SQLITE_OK
                        : this.Deny(CommandSpec.Message("sqlite3", "denied", ("what", $"PRAGMA {pragma.ToLowerInvariant()}" + (arg2.utf8_to_string() is null ? "" : "=...")), ("hint", "")));
                case raw.SQLITE_FUNCTION:
                    string function = arg2.utf8_to_string() ?? "";
                    return function.Equals("load_extension", StringComparison.OrdinalIgnoreCase) || function.Equals("fts3_tokenizer", StringComparison.OrdinalIgnoreCase)
                        ? this.Deny(CommandSpec.Message("sqlite3", "denied", ("what", function.ToLowerInvariant() + "()"), ("hint", "")))
                        : raw.SQLITE_OK;
                default:
                    return raw.SQLITE_OK;
            }
        }
        catch (Exception)
        {
            return raw.SQLITE_DENY;
        }
    }

    private static bool PragmaAllowed(string pragma, string? value)
    {
        if (s_queryPragmas.Contains(pragma) && (value is null || IsNameArgument(pragma)))
        {
            return true;
        }

        if (!s_settablePragmas.Contains(pragma))
        {
            return false;
        }

        if (value is null)
        {
            return true;
        }

        return pragma.ToLowerInvariant() switch
        {
            "cache_size" => long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n) && n is >= -262_144 and <= 4_096,
            "journal_mode" => s_journalModes.Contains(value),
            _ => true,
        };
    }

    // the reporting pragmas that take an argument: a table or index name, a row limit, or a mode
    private static bool IsNameArgument(string pragma) => pragma.ToLowerInvariant() is "table_info" or "table_xinfo" or "table_list"
        or "index_list" or "index_info" or "index_xinfo" or "foreign_key_list" or "foreign_key_check" or "integrity_check"
        or "quick_check" or "optimize" or "incremental_vacuum" or "wal_checkpoint";

    private int Deny(string reason)
    {
        this.DenyReason = reason;
        return raw.SQLITE_DENY;
    }

    private int Progress(object userData)
    {
        try
        {
            return this.Check(++this._progressCalls % MemoryCheckEvery == 0) ? 0 : 1;
        }
        catch (Exception)
        {
            return 1;
        }
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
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
    /// How much SQLite memory one run may add, in megabytes.
    /// </summary>
    internal const int MemoryBudgetMb = 256;

    private const int ProgressInterval = 100;
    private const int MaxExprDepth = 200, MaxTriggerDepth = 100, MaxAttached = 10;

    // pragmas whose setting reaches outside this connection or undoes the lockdown; reading them is harmless
    private static readonly HashSet<string> s_lockedPragmas = new(StringComparer.OrdinalIgnoreCase)
    {
        "temp_store", "temp_store_directory", "data_store_directory", "mmap_size", "soft_heap_limit", "hard_heap_limit",
        "threads", "trusted_schema", "writable_schema", "cell_size_check",
    };

    private static readonly object s_init = new();
    private static bool s_ready;

    private readonly CommandContext _ctx;
    private readonly sqlite3 _db;
    private readonly List<DbFile> _files = [];
    private readonly HashSet<string> _detaching = new(StringComparer.OrdinalIgnoreCase);
    private long _memoryCeiling;
    private bool _deserializing; // sqlite3_deserialize runs an ATTACH of its own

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

    private SqliteDatabase(CommandContext ctx, sqlite3 db)
    {
        this._ctx = ctx;
        this._db = db;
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
    /// Sets the SQLite provider once, unless the host already chose one (for example Microsoft.Data.Sqlite or SQLCipher).
    /// </summary>
    /// <returns>An error message when the library is too old, else <see langword="null"/>.</returns>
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

        return raw.sqlite3_libversion_number() < 3_037_000
            ? CommandSpec.Message("sqlite3", "libraryTooOld", ("version", raw.sqlite3_libversion().utf8_to_string()))
            : null;
    }

    /// <summary>
    /// Opens a connection on <paramref name="file"/>: a machine path, or <see langword="null"/>, <c>""</c> or
    /// <c>:memory:</c> for a database that lives only in memory.
    /// </summary>
    /// <returns>The connection, or <see langword="null"/> with <paramref name="error"/> set.</returns>
    internal static SqliteDatabase? Open(CommandContext ctx, string? file, bool readOnly, out string? error)
    {
        int rc = raw.sqlite3_open_v2("topwater", out var db, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE, "memdb");
        if (rc != raw.SQLITE_OK)
        {
            error = "Error: " + raw.sqlite3_errstr(rc).utf8_to_string();
            db.Dispose();
            return null;
        }

        var self = new SqliteDatabase(ctx, db);
        self.LockDown();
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

    private void LockDown()
    {
        var db = this._db;
        raw.sqlite3_db_config(db, raw.SQLITE_DBCONFIG_DEFENSIVE, 1, out _);
        raw.sqlite3_db_config(db, raw.SQLITE_DBCONFIG_TRUSTED_SCHEMA, 0, out _);
        raw.sqlite3_db_config(db, raw.SQLITE_DBCONFIG_ENABLE_LOAD_EXTENSION, 0, out _);
        raw.sqlite3_db_config(db, raw.SQLITE_DBCONFIG_ENABLE_FTS3_TOKENIZER, 0, out _);
        // the sqlite3 shell on Ubuntu accepts "text" as a string literal; agents rely on it
        raw.sqlite3_db_config(db, raw.SQLITE_DBCONFIG_DQS_DML, 1, out _);
        raw.sqlite3_db_config(db, raw.SQLITE_DBCONFIG_DQS_DDL, 1, out _);
        raw.sqlite3_enable_load_extension(db, 0);

        int maxValue = (int)Math.Min(this._ctx.Shell.Options.MaxStringBytes, int.MaxValue);
        raw.sqlite3_limit(db, raw.SQLITE_LIMIT_LENGTH, maxValue);
        raw.sqlite3_limit(db, raw.SQLITE_LIMIT_SQL_LENGTH, maxValue);
        raw.sqlite3_limit(db, raw.SQLITE_LIMIT_EXPR_DEPTH, MaxExprDepth);
        raw.sqlite3_limit(db, raw.SQLITE_LIMIT_TRIGGER_DEPTH, MaxTriggerDepth);
        raw.sqlite3_limit(db, raw.SQLITE_LIMIT_ATTACHED, MaxAttached);
        raw.sqlite3_limit(db, raw.SQLITE_LIMIT_WORKER_THREADS, 0);

        // the defaults of the sqlite3 shell, which this library's build changes; temporary data stays in memory
        raw.sqlite3_exec(db, "PRAGMA temp_store=MEMORY; PRAGMA foreign_keys=OFF; PRAGMA recursive_triggers=OFF; PRAGMA cell_size_check=ON;");
        raw.sqlite3_set_authorizer(db, this.Authorize, null);
        raw.sqlite3_progress_handler(db, ProgressInterval, this.Progress, null);
        this.ResetMemoryCeiling();
    }

    private void ResetMemoryCeiling() => this._memoryCeiling = raw.sqlite3_memory_used() + ((long)MemoryBudgetMb << 20);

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

        if (!this.Load(schema, file, false, out error))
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

        if (bytes is { Length: > 0 } || readOnly)
        {
            // a read-only empty file still needs a buffer, so that writes fail as they do on a read-only file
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
        this.ResetMemoryCeiling();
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
                    return arg2.utf8_to_string() is not null && s_lockedPragmas.Contains(pragma)
                        ? this.Deny(CommandSpec.Message("sqlite3", "denied", ("what", $"PRAGMA {pragma.ToLowerInvariant()}=..."), ("hint", "")))
                        : raw.SQLITE_OK;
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

    private int Deny(string reason)
    {
        this.DenyReason = reason;
        return raw.SQLITE_DENY;
    }

    private int Progress(object userData)
    {
        try
        {
            if (this._ctx.CancellationToken.IsCancellationRequested)
            {
                this.StopReason = CommandSpec.Message("sqlite3", "timeLimit");
                return 1;
            }

            // shortcut: SQLite counts memory for the whole process, so another connection's use counts here too; a
            // per-connection allocator would need a custom SQLite build
            if (raw.sqlite3_memory_used() > this._memoryCeiling)
            {
                this.StopReason = CommandSpec.Message("sqlite3", "memoryLimit", ("limit", MemoryBudgetMb.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                return 1;
            }

            return 0;
        }
        catch (Exception)
        {
            return 1;
        }
    }
}

// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SQLitePCL;

namespace Topwater.Sqlite;

/// <summary>
/// The <c>sqlite3</c> command: the shell's options, SQL arguments, input with dot-commands, and its output modes, over
/// a <see cref="SqliteDatabase"/>. Behaviour follows the sqlite3 3.45.1 shell on Ubuntu 24.04 (tests/corpus/sqlite3.jsonl).
/// </summary>
/// <remarks>
/// The dot-commands are the ones agents use to look around, load and export data: .tables .schema .indexes .headers
/// .mode .separator .nullvalue .import .read .dump .output .once .open .save/.backup .databases .print .bail .echo
/// .shell/.system .help .quit .exit. Everything that would reach the host is routed through the machine (files, .shell)
/// or refused (.load). The rest (.archive, .clone, .excel, .width, .timer, ...) is reported as unknown.
/// </remarks>
internal sealed partial class SqliteCommand
{
    private const string Name = "sqlite3";
    private const int MaxReadDepth = 20;

    private readonly CommandContext _ctx;
    private readonly SqliteOutput _out = new();
    private SqliteDatabase _db = null!;
    private SqliteDatabase.Run _run = null!;
    private sqlite3_stmt? _printf;
    private bool _readOnly, _bail, _echo, _quit, _failed;
    private int? _exitCode;
    private int _argCode = 1, _readDepth;
    private MachineFileWriter? _file;
    private int _once; // .once: dot-commands left before the file closes (in input, the next SQL closes it)

    private SqliteCommand(CommandContext ctx)
    {
        this._ctx = ctx;
    }

    private TextWriter Writer => this._file ?? this._ctx.Stdout;

    /// <summary>
    /// Runs the command.
    /// </summary>
    internal static async Task<int> RunAsync(CommandContext ctx)
    {
        var command = new SqliteCommand(ctx);
        try
        {
            return await command.MainAsync().ConfigureAwait(false);
        }
        finally
        {
            command.Shutdown();
        }
    }

    private static string Msg(string key, params (string Name, string Value)[] values) => CommandSpec.Message(Name, key, values);

    private void Error(string text) => this._ctx.Stderr.WriteLine(text);

    private async Task<int> MainAsync()
    {
        if (SqliteDatabase.EnsureLibrary() is { } unusable)
        {
            this.Error(unusable);
            return 1;
        }

        this._run = SqliteDatabase.Run.Begin(); // for this async flow only: .shell's nested sqlite3 sees it as its outer run

        string? file = null;
        bool haveFile = false, optionsDone = false;
        var sql = new List<string>();
        var cmds = new List<string>();
        var args = this._ctx.Args;
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (!optionsDone && a == "--")
            {
                optionsDone = true;
                continue;
            }

            if (optionsDone || a.Length < 2 || a[0] != '-')
            {
                if (!haveFile)
                {
                    (file, haveFile) = (a, true);
                }
                else
                {
                    sql.Add(a);
                }

                continue;
            }

            string o = a.StartsWith("--", StringComparison.Ordinal) ? a[1..] : a;
            string? Value()
            {
                if (i + 1 < args.Count)
                {
                    return args[++i];
                }

                this.Error(Msg("missingArgument", ("option", o)));
                return null;
            }

            switch (o)
            {
                case "-bail": this._bail = true; break;
                case "-batch" or "-interactive": break;
                case "-echo": this._echo = true; break;
                case "-readonly": this._readOnly = true; break;
                case "-header": (this._out.Headers, this._out.HeadersSet) = (true, true); break;
                case "-noheader": (this._out.Headers, this._out.HeadersSet) = (false, true); break;
                case "-box" or "-column" or "-csv" or "-json" or "-line" or "-list" or "-markdown" or "-quote" or "-table" or "-tabs":
                    this._out.SetMode(o[1..], dot: false);
                    break;
                case "-cmd" or "-newline" or "-nullvalue" or "-separator":
                    if (Value() is not { } v)
                    {
                        return 1;
                    }

                    if (o == "-cmd")
                    {
                        cmds.Add(v);
                    }
                    else if (o == "-newline")
                    {
                        this._out.RowSeparator = v;
                    }
                    else if (o == "-nullvalue")
                    {
                        this._out.NullValue = v;
                    }
                    else
                    {
                        this._out.ColumnSeparator = v;
                    }

                    break;
                case "-version":
                    this._ctx.Stdout.Write(Version() + "\n");
                    return 0;
                case "-help":
                    this._ctx.Stderr.Write(CommandSpec.Of(Name).Help);
                    return 1;
                default:
                    this.Error(Msg("unknownOption", ("option", a)));
                    return 1;
            }
        }

        if (SqliteDatabase.Open(this._ctx, this._run, file, this._readOnly, out string? error) is not { } db)
        {
            this.Error(error!);
            return 1;
        }

        this._db = db;
        foreach (var c in cmds.Concat(sql))
        {
            if (!await this.RunArgumentAsync(c).ConfigureAwait(false))
            {
                return this._exitCode ?? this._argCode;
            }

            if (this._quit)
            {
                return this._exitCode ?? 0;
            }
        }

        if (sql.Count == 0)
        {
            await this.ProcessAsync(this._ctx.StdinText).ConfigureAwait(false);
        }

        return this._exitCode ?? (this._failed ? 1 : 0);
    }

    private static string Version()
    {
        string source = "";
        if (raw.sqlite3_open_v2("version", out var db, raw.SQLITE_OPEN_READWRITE, "memdb") == raw.SQLITE_OK
            && raw.sqlite3_prepare_v2(db, "SELECT sqlite_source_id()", out var stmt) == raw.SQLITE_OK)
        {
            using (stmt)
            {
                if (raw.sqlite3_step(stmt) == raw.SQLITE_ROW)
                {
                    source = " " + raw.sqlite3_column_text(stmt, 0).utf8_to_string();
                }
            }
        }

        db.Dispose();
        return raw.sqlite3_libversion().utf8_to_string() + source + (Environment.Is64BitProcess ? " (64-bit)" : " (32-bit)");
    }

    private void Shutdown()
    {
        this._printf?.Dispose();
        this._printf = null;
        this.CloseFile();
        this._db?.Close();
    }

    // ---- input ----

    private async Task<bool> RunArgumentAsync(string text)
    {
        bool ok = text.StartsWith('.') ? await this.DotAsync(text).ConfigureAwait(false) : this.RunSql(text, 0, argument: true);
        if (!ok)
        {
            this._failed = true;
        }

        return ok;
    }

    /// <summary>
    /// Runs input the way the shell reads standard input and <c>.read</c> files: dot-commands on their own lines, SQL
    /// gathered until it forms a complete statement, errors reported with the line they started on.
    /// </summary>
    /// <returns><see langword="false"/> when anything failed.</returns>
    private async Task<bool> ProcessAsync(string text)
    {
        bool ok = true;
        var sql = new StringBuilder();
        int start = 0;
        var lines = text.Split('\n');
        int count = text.EndsWith('\n') ? lines.Length - 1 : lines.Length;
        for (int i = 0; i < count && !this._quit; i++)
        {
            string line = lines[i];
            if (sql.Length == 0)
            {
                if (line.StartsWith('.'))
                {
                    if (this._echo)
                    {
                        this.Writer.Write(line + "\n");
                    }

                    if (!await this.DotAsync(line).ConfigureAwait(false))
                    {
                        (ok, this._failed) = (false, true);
                        if (this._bail)
                        {
                            this._quit = true;
                        }
                    }

                    continue;
                }

                if (line.StartsWith('#') || IsBlank(line))
                {
                    continue;
                }

                start = i + 1;
            }
            else
            {
                sql.Append('\n');
            }

            sql.Append(line);
            if (line.Contains(';') && raw.sqlite3_complete(sql.ToString()) != 0)
            {
                ok &= this.RunChunk(sql.ToString(), start);
                sql.Clear();
            }
        }

        if (sql.Length > 0 && !this._quit)
        {
            ok &= this.RunChunk(sql.ToString(), start);
        }

        return ok;
    }

    private bool RunChunk(string sql, int line)
    {
        if (this.RunSql(sql, line, argument: false))
        {
            return true;
        }

        this._failed = true;
        if (this._bail)
        {
            this._quit = true;
        }

        return false;
    }

    // Whitespace and comments only: such lines are skipped between statements.
    private static bool IsBlank(string line)
    {
        string t = line.Trim();
        return t.Length == 0 || t.StartsWith("--", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^ATTACH\s+(?:DATABASE\s+)?'((?:[^']|'')*)'\s+AS\s+(""(?:[^""]|"""")+""|\[[^\]]+\]|`(?:[^`]|``)+`|[A-Za-z_][A-Za-z0-9_$]*)\s*(?:;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AttachStatement();

    /// <summary>
    /// Runs one or more SQL statements and prints their results.
    /// </summary>
    /// <param name="sql">The SQL.</param>
    /// <param name="line">The input line it started on (for errors outside arguments).</param>
    /// <param name="argument">Whether it came from the command line, which words errors differently.</param>
    private bool RunSql(string sql, int line, bool argument)
    {
        if (this._echo)
        {
            this.Writer.Write(sql + "\n");
        }

        var db = this._db;
        string rest = sql;
        try
        {
            while (true)
            {
                rest = rest.TrimStart();
                if (rest.Length == 0)
                {
                    return true;
                }

                if (AttachStatement().Match(rest) is { Success: true } m && m.Groups[1].Value is not ("" or ":memory:"))
                {
                    if (!db.Attach(m.Groups[1].Value.Replace("''", "'"), UnquoteIdentifier(m.Groups[2].Value), out string? attachError))
                    {
                        return this.Fail(attachError!.StartsWith("Error: ", StringComparison.Ordinal) ? attachError[7..] : attachError, raw.SQLITE_CANTOPEN, prepare: true, line, argument);
                    }

                    rest = rest[m.Length..];
                    continue;
                }

                db.ClearReasons();
                if (!db.Check())
                {
                    return this.Fail(db.StopReason!, raw.SQLITE_INTERRUPT, prepare: false, line, argument);
                }

                int rc = raw.sqlite3_prepare_v2(db.Handle, rest, out var stmt, out string tail);
                using (stmt)
                {
                    if (rc != raw.SQLITE_OK)
                    {
                        return this.Fail(raw.sqlite3_errmsg(db.Handle).utf8_to_string(), rc, prepare: true, line, argument);
                    }

                    if (!stmt.IsInvalid)
                    {
                        db.BeforeStatement();
                        rc = this._out.Run(stmt, this.Writer, this.Real, this._ctx.Shell);
                        if (rc != raw.SQLITE_DONE)
                        {
                            string message = raw.sqlite3_errmsg(db.Handle).utf8_to_string();
                            raw.sqlite3_reset(stmt);
                            db.AfterStatement();
                            return this.Fail(message, rc, prepare: false, line, argument);
                        }

                        db.AfterStatement();
                    }
                }

                rest = tail;
            }
        }
        finally
        {
            if (this._once > 0 && !argument)
            {
                this.CloseFile();
            }
        }
    }

    private bool Fail(string message, int rc, bool prepare, int line, bool argument)
    {
        var db = this._db;
        this._ctx.CancellationToken.ThrowIfCancellationRequested(); // the shell reports its own time limit
        if (db.StopReason is { } stop)
        {
            message = stop;
            this._quit = true;
            this._exitCode = 1;
        }
        else if (db.DenyReason is { } denied)
        {
            message = denied;
        }

        string code = (rc & 0xff).ToString(CultureInfo.InvariantCulture);
        string lineText = line.ToString(CultureInfo.InvariantCulture);
        this.Error(argument
            ? (prepare ? Msg("prepareError", ("message", message)) : Msg("stepError", ("message", message), ("code", code)))
            : (prepare ? Msg("parseError", ("line", lineText), ("message", message)) : Msg("runtimeError", ("line", lineText), ("message", message), ("code", code))));
        this._argCode = prepare ? 1 : rc & 0xff;
        return false;
    }

    private static string UnquoteIdentifier(string s) => s.Length >= 2 && s[0] is '"' or '[' or '`'
        ? s[1..^1].Replace(s[0] == '"' ? "\"\"" : s[0] == '`' ? "``" : "\0", s[0] == '"' ? "\"" : s[0] == '`' ? "`" : "\0")
        : s;

    /// <summary>
    /// Writes a REAL as the shell's quote and JSON modes do: integral values with ".0", infinities as Inf, everything
    /// else through SQLite's own printf with 20 significant digits.
    /// </summary>
    private string Real(double r)
    {
        if (double.IsInfinity(r))
        {
            return r > 0 ? "Inf" : "-Inf";
        }

        if (Math.Abs(r) < 9.2e18 && r == Math.Floor(r))
        {
            return ((long)r).ToString(CultureInfo.InvariantCulture) + ".0";
        }

        if (this._printf is null && raw.sqlite3_prepare_v2(this._db.Handle, "SELECT printf('%!.20g', ?1)", out var stmt) == raw.SQLITE_OK)
        {
            this._printf = stmt;
        }

        if (this._printf is { } p)
        {
            raw.sqlite3_bind_double(p, 1, r);
            string? text = raw.sqlite3_step(p) == raw.SQLITE_ROW ? raw.sqlite3_column_text(p, 0).utf8_to_string() : null;
            raw.sqlite3_reset(p);
            if (text is not null)
            {
                return text;
            }
        }

        return r.ToString("R", CultureInfo.InvariantCulture);
    }

    // ---- helpers for the dot-commands ----

    /// <summary>
    /// Runs a query of the command's own and returns its rows as text (NULL as null).
    /// </summary>
    private List<string?[]> Query(string sql, params string[] values)
    {
        var rows = new List<string?[]>();
        if (raw.sqlite3_prepare_v2(this._db.Handle, sql, out var stmt) != raw.SQLITE_OK)
        {
            stmt.Dispose();
            return rows;
        }

        using (stmt)
        {
            for (int i = 0; i < values.Length; i++)
            {
                raw.sqlite3_bind_text(stmt, i + 1, values[i]);
            }

            while (raw.sqlite3_step(stmt) == raw.SQLITE_ROW)
            {
                rows.Add(Enumerable.Range(0, raw.sqlite3_column_count(stmt)).Select(i => raw.sqlite3_column_text(stmt, i).utf8_to_string()).ToArray());
            }
        }

        return rows;
    }

    private void CloseFile()
    {
        var file = this._file;
        (this._file, this._once) = (null, 0);
        file?.Flush();
    }

    /// <summary>
    /// Collects output for a machine file and writes it there a megabyte at a time.
    /// </summary>
    private sealed class MachineFileWriter(VirtualFileSystem fs, string path) : TextWriter
    {
        private const int Chunk = 1 << 20;
        private readonly StringBuilder _buffer = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            this._buffer.Append(value);
            this.Spill();
        }

        public override void Write(string? value)
        {
            this._buffer.Append(value);
            this.Spill();
        }

        private void Spill()
        {
            if (this._buffer.Length >= Chunk)
            {
                this.Flush();
            }
        }

        public override void Flush()
        {
            if (this._buffer.Length > 0)
            {
                fs.AppendAllText(path, this._buffer.ToString());
                this._buffer.Clear();
            }
        }
    }
}

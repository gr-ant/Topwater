// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;

namespace Topwater.Sqlite;

/// <content>
/// The dot-commands.
/// </content>
internal sealed partial class SqliteCommand
{
    // name, and how many letters of it are enough (the shell accepts abbreviations such as .header)
    private static readonly (string Name, int Min)[] s_dots =
    [
        ("backup", 3), ("bail", 3), ("databases", 2), ("dump", 2), ("echo", 2), ("exit", 2), ("headers", 3), ("help", 3),
        ("import", 2), ("indexes", 3), ("indices", 3), ("load", 2), ("mode", 2), ("nullvalue", 2), ("once", 2), ("open", 2),
        ("output", 2), ("print", 2), ("quit", 1), ("read", 2), ("save", 2), ("schema", 2), ("separator", 3), ("shell", 2),
        ("system", 2), ("tables", 2),
    ];

    /// <summary>
    /// Runs one dot-command line.
    /// </summary>
    /// <returns><see langword="false"/> when it failed.</returns>
    private async Task<bool> DotAsync(string line)
    {
        try
        {
            return await this.DotCommandAsync(line).ConfigureAwait(false);
        }
        finally
        {
            // the shell counts .once down after each dot-command, itself included
            if (this._once > 0 && --this._once == 0)
            {
                this.CloseFile();
            }
        }
    }

    private async Task<bool> DotCommandAsync(string line)
    {
        var args = Tokenize(line[1..]);
        if (args.Count == 0)
        {
            return true;
        }

        string given = args[0];
        string? dot = s_dots.FirstOrDefault(d => given.Length >= d.Min && d.Name.StartsWith(given, StringComparison.Ordinal)).Name;
        switch (dot)
        {
            case "quit":
                this._quit = true;
                return true;
            case "exit":
                this._quit = true;
                this._exitCode = args.Count > 1 && int.TryParse(args[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int code) ? code : 0;
                return true;
            case "headers" or "bail" or "echo":
                if (args.Count != 2)
                {
                    return this.Usage($".{dot} on|off");
                }

                if (Bool(args[1]) is not { } on)
                {
                    this.Error(Msg("notBoolean", ("value", args[1])));
                    on = false;
                }

                if (dot == "headers")
                {
                    (this._out.Headers, this._out.HeadersSet) = (on, true);
                }
                else if (dot == "bail")
                {
                    this._bail = on;
                }
                else
                {
                    this._echo = on;
                }

                return true;
            case "mode":
                if (args.Count == 1)
                {
                    this.Writer.Write($"current output mode: {this._out.Mode}\n");
                    return true;
                }

                if (!this._out.SetMode(args[1], dot: true))
                {
                    this.Error(Msg("badMode"));
                    return false;
                }

                return true;
            case "separator":
                if (args.Count is < 2 or > 3)
                {
                    return this.Usage(".separator COL ?ROW?");
                }

                this._out.ColumnSeparator = SqliteText.Unescape(args[1]);
                if (args.Count == 3)
                {
                    this._out.RowSeparator = SqliteText.Unescape(args[2]);
                }

                return true;
            case "nullvalue":
                if (args.Count != 2)
                {
                    return this.Usage(".nullvalue STRING");
                }

                this._out.NullValue = SqliteText.Unescape(args[1]);
                return true;
            case "print":
                this.Writer.Write(string.Join(" ", args.Skip(1)) + "\n");
                return true;
            case "tables" or "indexes" or "indices":
                return this.Tables(dot == "tables", args.Count > 1 ? args[1] : null);
            case "schema":
                return this.Schema(args.Count > 1 ? args[1] : null);
            case "databases":
                return this.Databases();
            case "dump":
                return this.Dump(args.Skip(1).ToList());
            case "import":
                return this.Import(args);
            case "read":
                return await this.ReadAsync(args).ConfigureAwait(false);
            case "output" or "once":
                return this.Output(dot, args);
            case "open":
                return this.Open(args);
            case "save" or "backup":
                return this.Save(args);
            case "shell" or "system":
                return await this.ShellAsync(args).ConfigureAwait(false);
            case "load":
                this.Error(Msg("notAvailable", ("command", "load"), ("reason", "an extension would run host code")));
                return false;
            case "help":
                this.Writer.Write(Msg("dotHelp") + "\n");
                return true;
            default:
                this.Error(Msg("unknownDot", ("command", given)));
                return false;
        }
    }

    private bool Usage(string usage)
    {
        this.Error(Msg("dotUsage", ("usage", usage)));
        return false;
    }

    private static bool? Bool(string s) => s.ToLowerInvariant() switch
    {
        "on" or "yes" or "true" or "1" => true,
        "off" or "no" or "false" or "0" => false,
        _ => null,
    };

    /// <summary>
    /// Splits a dot-command into words: 'single' quotes keep text as it is, "double" quotes take backslash escapes.
    /// </summary>
    private static List<string> Tokenize(string s)
    {
        var words = new List<string>();
        int i = 0;
        while (true)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
            {
                i++;
            }

            if (i >= s.Length)
            {
                return words;
            }

            var w = new StringBuilder();
            char q = s[i];
            if (q is '\'' or '"')
            {
                for (i++; i < s.Length && s[i] != q; i++)
                {
                    if (q == '"' && s[i] == '\\' && i + 1 < s.Length)
                    {
                        w.Append(s[i++]);
                    }

                    w.Append(s[i]);
                }

                i++;
                words.Add(q == '"' ? SqliteText.Unescape(w.ToString()) : w.ToString());
            }
            else
            {
                while (i < s.Length && !char.IsWhiteSpace(s[i]))
                {
                    w.Append(s[i++]);
                }

                words.Add(w.ToString());
            }
        }
    }

    private bool Tables(bool tables, string? pattern)
    {
        var names = new List<string>();
        foreach (string schema in this._db.Schemas())
        {
            string prefix = schema == "main" ? "" : schema + ".";
            string sql = tables
                ? $"SELECT name FROM {SqliteText.QuoteIdentifier(schema)}.sqlite_schema WHERE type IN ('table','view') AND name NOT LIKE 'sqlite_%'"
                : $"SELECT name FROM {SqliteText.QuoteIdentifier(schema)}.sqlite_schema WHERE type='index'";
            sql += pattern is null ? "" : tables ? " AND name LIKE ?1" : " AND tbl_name LIKE ?1";
            names.AddRange(this.Query(sql, pattern is null ? [] : [pattern]).Select(r => prefix + r[0]));
        }

        names.Sort(StringComparer.Ordinal);
        SqliteText.Columns(this.Writer, names);
        return true;
    }

    // A table whose stored name is quoted is shown with IF NOT EXISTS, as the shell does, so a dump can be replayed.
    private static string SchemaText(string sql) =>
        Regex.IsMatch(sql, "^CREATE TABLE ['\"]") ? "CREATE TABLE IF NOT EXISTS " + sql[13..] : sql;

    private bool Schema(string? pattern)
    {
        var sb = new StringBuilder();
        foreach (string schema in this._db.Schemas())
        {
            string sql = $"SELECT sql, type, name FROM {SqliteText.QuoteIdentifier(schema)}.sqlite_schema WHERE sql IS NOT NULL"
                + (pattern is null ? "" : " AND name LIKE ?1") + " ORDER BY rowid";
            foreach (var row in this.Query(sql, pattern is null ? [] : [pattern]))
            {
                sb.Append(SchemaText(row[0]!));
                if (row[1] == "view")
                {
                    var columns = this.Query("SELECT name FROM pragma_table_info(?1, ?2)", row[2]!, schema).Select(c => SqliteText.MaybeQuote(c[0]!));
                    sb.Append($"\n/* {SqliteText.MaybeQuote(row[2]!)}({string.Join(",", columns)}) */");
                }

                sb.Append(";\n");
            }
        }

        this.Writer.Write(sb.ToString());
        return true;
    }

    private bool Databases()
    {
        var sb = new StringBuilder();
        foreach (string schema in this._db.Schemas())
        {
            bool readOnly = this._db.IsReadOnly(schema) || raw.sqlite3_db_readonly(this._db.Handle, schema) == 1;
            sb.Append($"{schema}: {this._db.PathOf(schema) ?? "\"\""} {(readOnly ? "r/o" : "r/w")}\n");
        }

        this.Writer.Write(sb.ToString());
        return true;
    }

    /// <summary>
    /// Writes the main database as SQL: tables with their rows, then indexes, triggers and views.
    /// </summary>
    private bool Dump(List<string> patterns)
    {
        string filter = patterns.Count == 0 ? "" : " AND (" + string.Join(" OR ", patterns.Select((_, i) => $"tbl_name LIKE ?{i + 1}")) + ")";
        string[] values = [.. patterns];
        var w = this.Writer;
        w.Write("PRAGMA foreign_keys=OFF;\nBEGIN TRANSACTION;\n");
        // a virtual table is written as its CREATE VIRTUAL TABLE and its rows, and SQLite rebuilds the shadow tables
        // that hold its data; the real shell writes those through PRAGMA writable_schema, which this machine refuses
        var shadows = this.Query("SELECT name FROM pragma_table_list WHERE schema='main' AND type='shadow'").Select(r => r[0]!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tables = this.Query("SELECT name, sql FROM sqlite_schema WHERE sql IS NOT NULL AND type='table'" + filter
            + " ORDER BY name='sqlite_sequence', rowid", values);
        foreach (var t in tables)
        {
            string name = t[0]!, sql = t[1]!;
            if (name == "sqlite_sequence")
            {
                w.Write("DELETE FROM sqlite_sequence;\n");
            }
            else if (name.StartsWith("sqlite_", StringComparison.Ordinal) || shadows.Contains(name))
            {
                continue; // shortcut: sqlite_stat* (ANALYZE results) are left out; the real shell writes them back too
            }
            else
            {
                w.Write(SchemaText(sql) + ";\n");
            }

            if (!this.DumpRows(name))
            {
                return false;
            }
        }

        foreach (var row in this.Query("SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL AND type IN ('index','trigger','view')" + filter + " ORDER BY rowid", values))
        {
            w.Write(row[0] + ";\n");
        }

        w.Write("COMMIT;\n");
        return true;
    }

    private bool DumpRows(string table)
    {
        string DumpReal(double r) => double.IsInfinity(r) ? (r > 0 ? "9.0e+999" : "-9.0e+999") : this.Real(r);
        string quoted = SqliteText.MaybeQuote(table);
        if (raw.sqlite3_prepare_v2(this._db.Handle, "SELECT * FROM " + SqliteText.QuoteIdentifier(table), out var stmt) != raw.SQLITE_OK)
        {
            stmt.Dispose();
            return true;
        }

        using (stmt)
        {
            int n = raw.sqlite3_column_count(stmt);
            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                var values = Enumerable.Range(0, n).Select(i => SqliteText.Literal(Cell.Read(stmt, i), DumpReal, dump: true));
                this.Writer.Write($"INSERT INTO {quoted} VALUES({string.Join(",", values)});\n");
            }

            if (rc != raw.SQLITE_DONE)
            {
                return this.Fail(raw.sqlite3_errmsg(this._db.Handle).utf8_to_string(), rc, prepare: false, 0, argument: true);
            }
        }

        return true;
    }

    private string? ReadMachineFile(string file)
    {
        try
        {
            return this._ctx.Fs.ReadAllText(this._ctx.ResolvePath(file));
        }
        catch (ShellException)
        {
            this.Error(Msg("cannotOpenFile", ("file", file)));
            return null;
        }
    }

    private async Task<bool> ReadAsync(List<string> args)
    {
        if (args.Count != 2)
        {
            return this.Usage(".read FILE");
        }

        if (this._readDepth >= MaxReadDepth)
        {
            this.Error(Msg("readTooDeep", ("depth", MaxReadDepth.ToString(CultureInfo.InvariantCulture))));
            return false;
        }

        if (this.ReadMachineFile(args[1]) is not { } text)
        {
            return false;
        }

        this._readDepth++;
        try
        {
            return await this.ProcessAsync(text).ConfigureAwait(false);
        }
        finally
        {
            this._readDepth--;
        }
    }

    private bool Output(string dot, List<string> args)
    {
        this.CloseFile();
        if (args.Count == 1 || (dot == "output" && args[1] == "stdout"))
        {
            return dot == "output" || this.Usage(".once FILE");
        }

        string path = this._ctx.ResolvePath(args[1]);
        try
        {
            this._ctx.Fs.WriteAllText(path, ""); // created or emptied now, as the shell does when it opens the file
        }
        catch (ShellException)
        {
            this.Error(Msg("cannotOpenFile", ("file", args[1])));
            return false;
        }

        this._file = new MachineFileWriter(this._ctx.Fs, path);
        this._once = dot == "once" ? 2 : 0;
        return true;
    }

    private bool Open(List<string> args)
    {
        bool fresh = false, readOnly = false;
        string? file = null;
        foreach (string a in args.Skip(1))
        {
            switch (a)
            {
                case "--new": fresh = true; break;
                case "--readonly": readOnly = true; break;
                default:
                    if (a.StartsWith('-') || file is not null)
                    {
                        return this.Usage(".open ?--new? ?--readonly? ?FILE?");
                    }

                    file = a;
                    break;
            }
        }

        this._printf?.Dispose();
        this._printf = null;
        this._db.Close();
        if (fresh && file is not null)
        {
            try
            {
                this._ctx.Fs.WriteAllBytes(this._ctx.ResolvePath(file), []);
            }
            catch (ShellException)
            {
                // Open reports it
            }
        }

        if (SqliteDatabase.Open(this._ctx, this._run, file, readOnly, out string? error) is { } db)
        {
            this._db = db;
            return true;
        }

        this.Error(error!);
        if (SqliteDatabase.Open(this._ctx, this._run, null, false, out _) is { } memory)
        {
            this._db = memory;
        }
        else
        {
            (this._db, this._quit, this._exitCode) = (null!, true, 1);
        }

        return false;
    }

    private bool Save(List<string> args)
    {
        if (args.Count is < 2 or > 3)
        {
            return this.Usage($".{args[0]} ?DB? FILE");
        }

        string schema = args.Count == 3 ? args[1] : "main", file = args[^1];
        if (!this._db.Schemas().Contains(schema, StringComparer.OrdinalIgnoreCase))
        {
            this.Error(Msg("unknownDatabase", ("name", schema)));
            return false;
        }

        try
        {
            this._ctx.Fs.WriteAllBytes(this._ctx.ResolvePath(file), this._db.Serialize(schema));
            return true;
        }
        catch (ShellException e)
        {
            this.Error(Msg("writeFailed", ("file", file), ("reason", e.Message)));
            return false;
        }
    }

    /// <summary>
    /// Runs a command line in this machine's bash. The databases are saved first and loaded again afterwards, so the
    /// commands see the same files sqlite3 does.
    /// </summary>
    private async Task<bool> ShellAsync(List<string> args)
    {
        if (args.Count < 2)
        {
            return this.Usage($".{args[0]} CMD ARGS...");
        }

        string command = string.Join(" ", args.Skip(1).Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        this._file?.Flush();
        this._db.SaveAll();
        int code = await this._ctx.InvokeAsync(["bash", "-c", command]).ConfigureAwait(false);
        this._db.ReloadChanged();
        if (code != 0)
        {
            this.Error(Msg("systemReturns", ("code", code.ToString(CultureInfo.InvariantCulture))));
        }

        return true;
    }

    // ---- .import ----

    private bool Import(List<string> args)
    {
        string? file = null, table = null, schema = null;
        bool csv = false, ascii = false;
        int skip = 0;
        for (int i = 1; i < args.Count; i++)
        {
            string a = args[i];
            if (a is "--csv")
            {
                csv = true;
            }
            else if (a is "--ascii")
            {
                ascii = true;
            }
            else if (a is "-v")
            {
                continue;
            }
            else if (a is "--skip" or "--schema" && i + 1 < args.Count)
            {
                if (a == "--schema")
                {
                    schema = args[++i];
                }
                else if (!int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out skip))
                {
                    return this.Usage(ImportUsage);
                }
            }
            else if (a.StartsWith('-') || table is not null)
            {
                return this.Usage(ImportUsage);
            }
            else if (file is null)
            {
                file = a;
            }
            else
            {
                table = a;
            }
        }

        if (file is null || table is null)
        {
            return this.Usage(ImportUsage);
        }

        if (this.ReadMachineFile(file) is not { } text)
        {
            return false;
        }

        csv |= !ascii && this._out.Mode == "csv";
        var reader = new RecordReader(text, csv, ascii ? "\x1f" : this._out.ColumnSeparator, ascii ? "\x1e" : "\n", this._ctx.CancellationToken) { MaxFields = 1 };
        for (int k = 0; k < skip && reader.Next(); k++)
        {
        }

        string target = (schema is null ? "" : SqliteText.QuoteIdentifier(schema) + ".") + SqliteText.QuoteIdentifier(table);
        var db = this._db.Handle;
        int columns = 0;
        if (raw.sqlite3_prepare_v2(db, "SELECT * FROM " + target, out var probe) == raw.SQLITE_OK)
        {
            columns = raw.sqlite3_column_count(probe);
        }

        probe.Dispose();
        if (columns == 0)
        {
            // one more than a table may have: enough to report the header as too wide without holding all of it
            reader.MaxFields = raw.sqlite3_limit(db, raw.SQLITE_LIMIT_COLUMN, -1) + 1;
            if (!reader.Next())
            {
                return true;
            }

            if (reader.Fields.Any(f => reader.Span(f).Length > MaxColumnName))
            {
                this.Error(Msg("importLongName", ("file", file), ("limit", MaxColumnName.ToString(CultureInfo.InvariantCulture))));
                return false;
            }

            var names = reader.Fields.Select(reader.Text).ToList();
            string create = $"CREATE TABLE {target}(\n{string.Join(", ", names.Select(n => SqliteText.QuoteIdentifier(n) + " TEXT"))})";
            if (!this.RunSql(create, 0, argument: true))
            {
                return false;
            }

            columns = names.Count;
        }

        reader.MaxFields = columns + 1;
        string insert = $"INSERT INTO {target} VALUES({string.Join(",", Enumerable.Repeat("?", columns))})";
        if (raw.sqlite3_prepare_v2(db, insert, out var stmt) != raw.SQLITE_OK)
        {
            this.Error(Msg("dotError", ("message", raw.sqlite3_errmsg(db).utf8_to_string())));
            stmt.Dispose();
            return false;
        }

        // one record at a time, in one transaction; an unfinished import is rolled back when the connection closes
        bool begun = raw.sqlite3_get_autocommit(db) != 0 && raw.sqlite3_exec(db, "BEGIN") == raw.SQLITE_OK;
        bool ok = true;
        long count = 0;
        using (stmt)
        {
            while (reader.Next())
            {
                if (++count % 1000 == 0 && !this._db.Check())
                {
                    this._ctx.CancellationToken.ThrowIfCancellationRequested();
                    this.Error(Msg("dotError", ("message", this._db.StopReason!)));
                    (this._quit, this._exitCode, ok) = (true, 1, false);
                    break;
                }

                var fields = reader.Fields;
                if (reader.Count != columns)
                {
                    string at = reader.Line.ToString(CultureInfo.InvariantCulture), expected = columns.ToString(CultureInfo.InvariantCulture), found = reader.Count.ToString(CultureInfo.InvariantCulture);
                    this.Error(Msg(reader.Count > columns ? "importExtra" : "importShort", ("file", file), ("line", at), ("expected", expected), ("found", found)));
                }

                raw.sqlite3_clear_bindings(stmt);
                int rc = raw.SQLITE_OK;
                for (int i = 0; i < Math.Min(columns, fields.Count) && rc == raw.SQLITE_OK; i++)
                {
                    rc = raw.sqlite3_bind_text16(stmt, i + 1, reader.Span(fields[i]));
                }

                if (rc != raw.SQLITE_OK)
                {
                    // a field over SQLite's length limit: the row is left out, and said so
                    this.Error(Msg("importFailed", ("file", file), ("line", reader.Line.ToString(CultureInfo.InvariantCulture)), ("message", raw.sqlite3_errstr(rc).utf8_to_string())));
                    continue;
                }

                rc = raw.sqlite3_step(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    if (this._db.StopReason is { } stop)
                    {
                        this._ctx.CancellationToken.ThrowIfCancellationRequested();
                        this.Error(Msg("dotError", ("message", stop)));
                        (this._quit, this._exitCode, ok) = (true, 1, false);
                        break;
                    }

                    this.Error(Msg("importFailed", ("file", file), ("line", reader.Line.ToString(CultureInfo.InvariantCulture)), ("message", raw.sqlite3_errmsg(db).utf8_to_string())));
                }

                raw.sqlite3_reset(stmt);
            }
        }

        if (begun)
        {
            raw.sqlite3_exec(db, ok ? "COMMIT" : "ROLLBACK");
        }

        return ok;
    }

    // a header field longer than this is not a column name; it would be copied several times over to make the table
    private const int MaxColumnName = 4096;

    private const string ImportUsage = ".import ?--csv? ?--skip N? ?--schema S? FILE TABLE";

    /// <summary>
    /// Reads .import's input one record at a time, without copying unquoted fields: CSV (commas, double quotes around a
    /// field that holds commas, quotes or line breaks, a CR before the line feed dropped), or text split by separators.
    /// </summary>
    private sealed class RecordReader(string text, bool csv, string columnSeparator, string rowSeparator, CancellationToken cancellationToken)
    {
        private int _pos, _line = 1;

        /// <summary>
        /// Gets or sets how many fields of a record are kept; the rest are only counted, so one huge record costs nothing.
        /// </summary>
        internal int MaxFields { get; set; } = int.MaxValue;

        /// <summary>
        /// Gets how many fields the current record has, kept or not.
        /// </summary>
        internal int Count { get; private set; }

        /// <summary>
        /// Gets the fields of the current record: a range of the input, or the text of a quoted field with "" inside.
        /// </summary>
        internal List<(int Start, int Length, string? Text)> Fields { get; } = [];

        /// <summary>
        /// Gets the line the current record started on.
        /// </summary>
        internal int Line { get; private set; }

        internal ReadOnlySpan<char> Span((int Start, int Length, string? Text) f) => f.Text is { } t ? t.AsSpan() : text.AsSpan(f.Start, f.Length);

        internal string Text((int Start, int Length, string? Text) f) => f.Text ?? text.Substring(f.Start, f.Length);

        private void Add((int Start, int Length, string? Text) field)
        {
            if (this.Fields.Count < this.MaxFields)
            {
                this.Fields.Add(field);
            }

            if ((++this.Count & 0xffff) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private bool Keeping => this.Fields.Count < this.MaxFields;

        internal bool Next()
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.Fields.Clear();
            this.Count = 0;
            if (this._pos >= text.Length)
            {
                return false;
            }

            this.Line = this._line;
            return csv ? this.NextCsv() : this.NextPlain();
        }

        private bool NextPlain()
        {
            int end = text.IndexOf(rowSeparator, this._pos, StringComparison.Ordinal);
            int stop = end < 0 ? text.Length : end;
            for (int start = this._pos; ;)
            {
                int sep = columnSeparator.Length == 0 ? -1 : text.IndexOf(columnSeparator, start, stop - start, StringComparison.Ordinal);
                if (sep < 0)
                {
                    this.Add((start, stop - start, null));
                    break;
                }

                this.Add((start, sep - start, null));
                start = sep + columnSeparator.Length;
            }

            this._pos = end < 0 ? text.Length : end + rowSeparator.Length;
            this._line++;
            return true;
        }

        private bool NextCsv()
        {
            int i = this._pos, n = text.Length;
            while (true)
            {
                if (i < n && text[i] == '"')
                {
                    StringBuilder? escaped = null;
                    int start = ++i;
                    while (i < n && !(text[i] == '"' && (i + 1 >= n || text[i + 1] != '"')))
                    {
                        if (text[i] == '"')
                        {
                            if (this.Keeping)
                            {
                                (escaped ??= new StringBuilder()).Append(text, start, i - start + 1);
                            }

                            start = i += 2;
                            continue;
                        }

                        if (text[i] == '\n')
                        {
                            this._line++;
                        }

                        i++;
                    }

                    this.Add(escaped is null ? (start, i - start, null) : (0, 0, escaped.Append(text, start, i - start).ToString()));
                    while (i < n && text[i] != ',' && text[i] != '\n')
                    {
                        i++; // the closing quote, and anything after it up to the next separator
                    }
                }
                else
                {
                    int start = i;
                    while (i < n && text[i] != ',' && text[i] != '\n')
                    {
                        i++;
                    }

                    int end = i < n && i > start && text[i - 1] == '\r' ? i - 1 : i;
                    this.Add((start, end - start, null));
                }

                if (i < n && text[i] == ',')
                {
                    i++;
                    continue;
                }

                if (i < n)
                {
                    i++; // the line feed
                    this._line++;
                }

                this._pos = i;
                return true;
            }
        }
    }
}

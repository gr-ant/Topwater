// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SQLitePCL;

namespace Topwater.Sqlite;

/// <summary>
/// One value of a result row, read once from the statement.
/// </summary>
internal readonly record struct Cell(int Type, string? Text, byte[]? Blob, double Real)
{
    internal static Cell Read(sqlite3_stmt stmt, int i)
    {
        int type = raw.sqlite3_column_type(stmt, i);
        return type switch
        {
            raw.SQLITE_NULL => new Cell(type, null, null, 0),
            raw.SQLITE_BLOB => new Cell(type, null, raw.sqlite3_column_blob(stmt, i).ToArray(), 0),
            raw.SQLITE_FLOAT => new Cell(type, null, null, raw.sqlite3_column_double(stmt, i)) with { Text = raw.sqlite3_column_text(stmt, i).utf8_to_string() },
            _ => new Cell(type, raw.sqlite3_column_text(stmt, i).utf8_to_string(), null, 0),
        };
    }

    /// <summary>
    /// Gets the value as the shell's list mode prints it: text, a number's text, a blob's bytes up to the first NUL.
    /// </summary>
    internal string Plain(string nullValue) => this.Type switch
    {
        raw.SQLITE_NULL => nullValue,
        raw.SQLITE_BLOB => Encoding.UTF8.GetString(this.Blob!.TakeWhile(b => b != 0).ToArray()),
        _ => this.Text ?? "",
    };
}

/// <summary>
/// The text helpers shared by the output modes, .dump and .import.
/// </summary>
internal static class SqliteText
{
    private static HashSet<string>? s_keywords;

    /// <summary>
    /// Quotes an identifier with double quotes, always.
    /// </summary>
    internal static string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    /// <summary>
    /// Quotes an identifier only when it needs it, as .dump writes table names.
    /// </summary>
    internal static string MaybeQuote(string name)
    {
        s_keywords ??= Keywords();
        bool plain = name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        return plain && !s_keywords.Contains(name) ? name : QuoteIdentifier(name);
    }

    private static HashSet<string> Keywords()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < raw.sqlite3_keyword_count(); i++)
        {
            raw.sqlite3_keyword_name(i, out string name);
            set.Add(name);
        }

        return set;
    }

    /// <summary>
    /// Quotes text as an SQL string literal.
    /// </summary>
    internal static string QuoteString(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>
    /// Writes a value as an SQL literal: quote mode and .dump (which spells newlines with <c>char(10)</c>).
    /// </summary>
    internal static string Literal(Cell c, Func<double, string> real, bool dump) => c.Type switch
    {
        raw.SQLITE_NULL => "NULL",
        raw.SQLITE_INTEGER => c.Text!,
        raw.SQLITE_FLOAT => real(c.Real),
        raw.SQLITE_BLOB => "X'" + Convert.ToHexString(c.Blob!).ToLowerInvariant() + "'",
        _ => dump ? DumpString(c.Text!) : QuoteString(c.Text!),
    };

    // shortcut: text that already holds a backslash-n is written the same way, so it reads back with a newline there;
    // the real shell picks another marker then. Upgrade if dumps of such text matter.
    private static string DumpString(string s)
    {
        if (s.IndexOfAny(['\n', '\r']) < 0)
        {
            return QuoteString(s);
        }

        string text = QuoteString(s.Replace("\r", "\\r").Replace("\n", "\\n"));
        if (s.Contains('\r'))
        {
            text = $"replace({text},'\\r',char(13))";
        }

        if (s.Contains('\n'))
        {
            text = $"replace({text},'\\n',char(10))";
        }

        return text;
    }

    /// <summary>
    /// Writes a string as JSON.
    /// </summary>
    internal static string Json(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    /// <summary>
    /// Writes a value for CSV: quoted when it is empty or holds a space, a control character, a quote, a non-ASCII
    /// character or the separator.
    /// </summary>
    internal static string Csv(string s, string separator)
    {
        bool quote = s.Length == 0 || s.Any(c => c <= ' ' || c is '"' or '\'' || c >= '\x7f') || (separator.Length > 0 && s.Contains(separator, StringComparison.Ordinal));
        return quote ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    /// <summary>
    /// Counts characters as the shell does when it lines up columns: one per code point.
    /// </summary>
    internal static int Width(string s) => s.EnumerateRunes().Count();

    internal static string PadRight(string s, int width) => s + new string(' ', Math.Max(0, width - Width(s)));

    internal static string Center(string s, int width)
    {
        int gap = Math.Max(0, width - Width(s));
        return new string(' ', gap / 2) + s + new string(' ', gap - gap / 2);
    }

    /// <summary>
    /// Turns the backslash escapes of a dot-command argument into characters.
    /// </summary>
    internal static string Unescape(string s)
    {
        if (!s.Contains('\\'))
        {
            return s;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 == s.Length)
            {
                sb.Append(s[i]);
                continue;
            }

            char n = s[++i];
            sb.Append(n switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', _ => n });
        }

        return sb.ToString();
    }

    /// <summary>
    /// Lays names out in columns 80 characters wide, as .tables and .indexes do.
    /// </summary>
    internal static void Columns(TextWriter w, IReadOnlyList<string> names)
    {
        if (names.Count == 0)
        {
            return;
        }

        int width = names.Max(Width);
        int columns = Math.Max(1, 80 / (width + 2));
        int rows = (names.Count + columns - 1) / columns;
        for (int r = 0; r < rows; r++)
        {
            var line = new StringBuilder();
            for (int j = r; j < names.Count; j += rows)
            {
                line.Append(j == r ? "" : "  ").Append(PadRight(names[j], width));
            }

            w.Write(line.Append('\n').ToString());
        }
    }
}

/// <summary>
/// How results are printed: the mode, separators and headers that .mode, .headers and the options set.
/// </summary>
internal sealed class SqliteOutput
{
    internal static readonly string[] Modes = ["box", "column", "csv", "json", "line", "list", "markdown", "quote", "table", "tabs"];

    internal string Mode { get; private set; } = "list";
    internal bool Headers { get; set; }
    internal bool HeadersSet { get; set; }
    internal string ColumnSeparator { get; set; } = "|";
    internal string RowSeparator { get; set; } = "\n";
    internal string NullValue { get; set; } = "";

    /// <summary>
    /// Sets the mode. <paramref name="dot"/>: as <c>.mode</c> does, which also resets the separators (CSV rows end with
    /// CRLF there) and turns headers on for column mode unless they were set.
    /// </summary>
    internal bool SetMode(string name, bool dot)
    {
        string mode = name switch { "lines" => "line", "columns" => "column", _ => name };
        if (!Modes.Contains(mode))
        {
            return false;
        }

        this.Mode = mode;
        switch (mode)
        {
            case "list": this.ColumnSeparator = "|"; break;
            case "csv": this.ColumnSeparator = ","; break;
            case "tabs": this.ColumnSeparator = "\t"; break;
            case "quote": this.ColumnSeparator = ","; break;
        }

        if (dot)
        {
            this.RowSeparator = mode == "csv" ? "\r\n" : "\n";
            if (mode == "column" && !this.HeadersSet)
            {
                this.Headers = true;
            }
        }

        return true;
    }

    /// <summary>
    /// Steps <paramref name="stmt"/> to the end, printing its rows.
    /// </summary>
    /// <returns>The last result code: <c>SQLITE_DONE</c>, or the error.</returns>
    internal int Run(sqlite3_stmt stmt, TextWriter w, Func<double, string> real, Shell shell)
    {
        long buffered = 0;
        int n = raw.sqlite3_column_count(stmt);
        var names = Enumerable.Range(0, n).Select(i => raw.sqlite3_column_name(stmt, i).utf8_to_string() ?? "").ToArray();
        bool columnar = this.Mode is "column" or "table" or "box" or "markdown";
        var rows = new List<string[]>();
        int count = 0, rc;
        while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
        {
            var cells = Enumerable.Range(0, n).Select(i => Cell.Read(stmt, i)).ToArray();
            if (columnar)
            {
                var row = cells.Select(c => c.Plain(this.NullValue)).ToArray();
                buffered += row.Sum(v => (long)v.Length + 2);
                if (buffered > shell.Options.MaxStringBytes)
                {
                    // columnar modes line up the whole result, so it is held until the end
                    throw shell.TooLarge("output", "use list or csv mode, or select fewer rows");
                }

                rows.Add(row);
            }
            else
            {
                this.Row(w, names, cells, count, real);
            }

            count++;
        }

        if (columnar && rows.Count > 0)
        {
            this.Columnar(w, names, rows);
        }
        else if (this.Mode == "json" && count > 0)
        {
            w.Write("]\n");
        }

        return rc;
    }

    private void Row(TextWriter w, string[] names, Cell[] cells, int index, Func<double, string> real)
    {
        var sb = new StringBuilder();
        switch (this.Mode)
        {
            case "line":
                int width = Math.Max(5, names.Length == 0 ? 0 : names.Max(SqliteText.Width));
                if (index > 0)
                {
                    sb.Append('\n');
                }

                for (int i = 0; i < cells.Length; i++)
                {
                    sb.Append(new string(' ', Math.Max(0, width - SqliteText.Width(names[i])))).Append(names[i]).Append(" = ").Append(cells[i].Plain(this.NullValue)).Append('\n');
                }

                break;
            case "json":
                sb.Append(index == 0 ? "[{" : ",\n{");
                for (int i = 0; i < cells.Length; i++)
                {
                    var c = cells[i];
                    sb.Append(i == 0 ? "" : ",").Append(SqliteText.Json(names[i])).Append(':').Append(c.Type switch
                    {
                        raw.SQLITE_NULL => "null",
                        raw.SQLITE_INTEGER => c.Text,
                        raw.SQLITE_FLOAT => real(c.Real),
                        raw.SQLITE_BLOB => SqliteText.Json(Encoding.UTF8.GetString(c.Blob!)),
                        _ => SqliteText.Json(c.Text!),
                    });
                }

                sb.Append('}');
                break;
            default: // list, tabs, csv, quote
                if (index == 0 && this.Headers)
                {
                    sb.Append(string.Join(this.ColumnSeparator, names.Select(this.Header))).Append(this.RowSeparator);
                }

                sb.Append(string.Join(this.ColumnSeparator, cells.Select(c => this.Value(c, real)))).Append(this.RowSeparator);
                break;
        }

        w.Write(sb.ToString());
    }

    private string Header(string name) => this.Mode switch
    {
        "csv" => SqliteText.Csv(name, this.ColumnSeparator),
        "quote" => SqliteText.QuoteString(name),
        _ => name,
    };

    private string Value(Cell c, Func<double, string> real) => this.Mode switch
    {
        "csv" => c.Type is raw.SQLITE_NULL ? this.NullValue
            : c.Type is raw.SQLITE_INTEGER or raw.SQLITE_FLOAT ? c.Text! : SqliteText.Csv(c.Plain(""), this.ColumnSeparator),
        "quote" => SqliteText.Literal(c, real, dump: false),
        _ => c.Plain(this.NullValue),
    };

    private void Columnar(TextWriter w, string[] names, List<string[]> rows)
    {
        var widths = names.Select((h, i) => Math.Max(SqliteText.Width(h), rows.Max(r => SqliteText.Width(r[i])))).ToArray();
        var sb = new StringBuilder();
        string Line(string left, string fill, string mid, string right) =>
            left + string.Join(mid, widths.Select(x => string.Concat(Enumerable.Repeat(fill, x + 2)))) + right + "\n";
        string Cells(IEnumerable<string> cells, string left, string mid, string right) => left + string.Join(mid, cells) + right + "\n";
        switch (this.Mode)
        {
            case "column":
                if (this.Headers)
                {
                    sb.Append(Cells(names.Select((h, i) => SqliteText.PadRight(h, widths[i])), "", "  ", ""));
                    sb.Append(Cells(widths.Select(x => new string('-', x)), "", "  ", ""));
                }

                foreach (var r in rows)
                {
                    sb.Append(Cells(r.Select((v, i) => SqliteText.PadRight(v, widths[i])), "", "  ", ""));
                }

                break;
            case "table":
                sb.Append(Line("+", "-", "+", "+"));
                sb.Append(Cells(names.Select((h, i) => SqliteText.Center(h, widths[i])), "| ", " | ", " |"));
                sb.Append(Line("+", "-", "+", "+"));
                foreach (var r in rows)
                {
                    sb.Append(Cells(r.Select((v, i) => SqliteText.PadRight(v, widths[i])), "| ", " | ", " |"));
                }

                sb.Append(Line("+", "-", "+", "+"));
                break;
            case "box":
                sb.Append(Line("┌", "─", "┬", "┐"));
                sb.Append(Cells(names.Select((h, i) => SqliteText.Center(h, widths[i])), "│ ", " │ ", " │"));
                sb.Append(Line("├", "─", "┼", "┤"));
                foreach (var r in rows)
                {
                    sb.Append(Cells(r.Select((v, i) => SqliteText.PadRight(v, widths[i])), "│ ", " │ ", " │"));
                }

                sb.Append(Line("└", "─", "┴", "┘"));
                break;
            default: // markdown
                sb.Append(Cells(names.Select((h, i) => SqliteText.Center(h, widths[i])), "| ", " | ", " |"));
                sb.Append(Line("|", "-", "|", "|"));
                foreach (var r in rows)
                {
                    sb.Append(Cells(r.Select((v, i) => SqliteText.PadRight(v, widths[i])), "| ", " | ", " |"));
                }

                break;
        }

        w.Write(sb.ToString());
    }
}

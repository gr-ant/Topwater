// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Topwater.PowerShell;

internal sealed partial class Evaluator
{
    /// <summary>
    /// Turns output into text as PowerShell's default display roughly does: scalars one per line, file items as a listing
    /// per directory, hashtables as a Name/Value table, objects as a table (four properties or fewer) or a list.
    /// </summary>
    /// <param name="items">The output.</param>
    /// <param name="layout"><c>table</c> or <c>list</c> to force a layout for objects, or <see langword="null"/>.</param>
    internal string FormatText(IReadOnlyList<object?> items, string? layout = null, int depth = 0)
    {
        if (depth > MaxValueDepth)
        {
            throw TooDeep();
        }

        var sb = new StringBuilder();
        int i = 0;
        while (i < items.Count)
        {
            this.WalkStep();
            this.CheckLength(sb.Length);
            var item = items[i];
            if (item is PsObject { Kind: "File" or "Directory" } && layout == null)
            {
                string parent = VirtualFileSystem.GetParent(this.ToStr(((PsObject)item).Get("FullName")));
                var run = this.Run(items, ref i, x => x is PsObject { Kind: "File" or "Directory" } f && VirtualFileSystem.GetParent(this.ToStr(f.Get("FullName"))) == parent);
                sb.Append("\n    Directory: ").Append(parent).Append("\n\n");
                this.Table(sb, ["UnixMode", "User", "LastWriteTime", "Size", "Name"], run.Select(f => new object?[]
                {
                    f.Get("UnixMode"), f.Get("User"),
                    f.Get("LastWriteTime") is DateTime t ? t.ToString("MM/dd/yyyy HH:mm", CultureInfo.InvariantCulture) : "",
                    f.Get("Length"), f.Get("Name"),
                }).ToList(), rightAlign: [false, false, true, true, false], leadingBlank: false);
                continue;
            }

            if (item is PsObject { IsHashtable: true })
            {
                var run = this.Run(items, ref i, x => x is PsObject { IsHashtable: true });
                var rows = run.SelectMany(h => h.Pairs.Select(kv => new object?[] { kv.Key, kv.Value })).ToList();
                this.Table(sb, ["Name", "Value"], rows, rightAlign: [false, false], minWidths: [30, 0]);
                continue;
            }

            if (item is PsObject { Kind: "" or "Path" } first)
            {
                var names = first.Names;
                var run = this.Run(items, ref i, x => x is PsObject { Kind: "" or "Path", IsHashtable: false } o && o.Names.SequenceEqual(names, StringComparer.OrdinalIgnoreCase));
                if (names.Count == 0)
                {
                    continue;
                }

                if (layout == "list" || (layout == null && names.Count > 4))
                {
                    int width = names.Max(n => n.Length);
                    sb.Append('\n');
                    foreach (var o in run)
                    {
                        foreach (var n in names)
                        {
                            sb.Append(n.PadRight(width)).Append(" : ").Append(this.Cell(o.Get(n))).Append('\n');
                        }

                        sb.Append('\n');
                    }
                }
                else
                {
                    this.Table(sb, names.ToList(), run.Select(o => names.Select(o.Get).ToArray()).ToList());
                }

                continue;
            }

            i++;
            if (item is IList<object?> nested)
            {
                sb.Append(this.FormatText(nested.ToList(), layout, depth + 1));
            }
            else if (item != null)
            {
                sb.Append(this.ToStr(item)).Append('\n');
            }
        }

        this.CheckLength(sb.Length);
        return sb.ToString();
    }

    private List<PsObject> Run(IReadOnlyList<object?> items, ref int i, Func<object?, bool> same)
    {
        var run = new List<PsObject>();
        while (i < items.Count && same(items[i]))
        {
            run.Add((PsObject)items[i]!);
            i++;
        }

        return run;
    }

    private string Cell(object? v) => v switch
    {
        null => "",
        IList<object?> list => "{" + string.Join(", ", list.Select(this.ToStr)) + "}",
        _ => this.ToStr(v),
    };

    /// <summary>
    /// Writes a table: a header, a line of dashes under each column name, and the rows. Number columns are right-aligned,
    /// and the last column is not padded.
    /// </summary>
    private void Table(StringBuilder sb, List<string> headers, List<object?[]> rows, bool[]? rightAlign = null, int[]? minWidths = null, bool leadingBlank = true)
    {
        var cells = rows.Select(r => r.Select(v => this.Str(this.Cell(v))).ToArray()).ToList();
        int n = headers.Count;
        var right = rightAlign ?? Enumerable.Range(0, n).Select(c => rows.Any(r => r[c] != null) && rows.All(r => r[c] == null || IsNumber(r[c]))).ToArray();
        var widths = Enumerable.Range(0, n).Select(c => Math.Max(Math.Max(headers[c].Length, minWidths?[c] ?? 0), cells.Count == 0 ? 0 : cells.Max(r => r[c].Length))).ToArray();
        string Line(IReadOnlyList<string> values)
        {
            var parts = new string[n];
            for (int c = 0; c < n; c++)
            {
                parts[c] = right[c] ? values[c].PadLeft(widths[c]) : c == n - 1 ? values[c] : values[c].PadRight(widths[c]);
            }

            return string.Join(" ", parts).TrimEnd();
        }

        if (leadingBlank)
        {
            sb.Append('\n');
        }

        sb.Append(Line(headers)).Append('\n');
        sb.Append(Line(headers.Select(h => new string('-', h.Length)).ToList())).Append('\n');
        foreach (var r in cells)
        {
            this.CheckLength(sb.Length);
            sb.Append(Line(r)).Append('\n');
        }

        sb.Append('\n');
    }
}

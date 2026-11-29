// Copyright (c) Grant Miller. Licensed under the MIT License.

// AgentVFS descriptions: a VFS.md for the machine's layout and a SKILL.md for its commands (docs/mounts.md#agentvfs).
// See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Topwater;

/// <summary>
/// Configures the <c>VFS.md</c> and <c>SKILL.md</c> that <see cref="AgentVfsExtensions"/> writes.
/// </summary>
[Experimental("TW008")]
public sealed class AgentVfsOptions
{
    /// <summary>
    /// Gets or sets the <c>name</c> in the front matter of <c>VFS.md</c>. It is reduced to lowercase letters, digits and
    /// hyphens, at most 64 characters.
    /// </summary>
    public string VfsName { get; set; } = "virtual-filesystem";

    /// <summary>
    /// Gets or sets the <c>description</c> in the front matter of <c>VFS.md</c>, at most 1024 characters on one line.
    /// </summary>
    public string VfsDescription { get; set; } = "The layout of this machine's files and of the sources mounted into it.";

    /// <summary>
    /// Gets or sets the <c>name</c> in the front matter of <c>SKILL.md</c>, reduced like <see cref="VfsName"/>.
    /// </summary>
    public string SkillName { get; set; } = "shell-commands";

    /// <summary>
    /// Gets or sets the <c>description</c> in the front matter of <c>SKILL.md</c>, at most 1024 characters on one line.
    /// </summary>
    public string SkillDescription { get; set; } =
        "The commands this machine's bash shell can run: the programs the host added and the built-in ones.";

    /// <summary>
    /// Gets the host's descriptions by absolute path. One for a mount's path replaces the description made from the
    /// mount; any other adds a row to the <c>VFS.md</c> table.
    /// </summary>
    public IDictionary<string, string> PathDescriptions { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Gets layout texts by absolute path, such as what <see cref="Connectors.MirageSource.LayoutAsync"/> returns: several
    /// lines on how a folder's files are organized.
    /// </summary>
    /// <remarks>
    /// Each goes under <c>## Layouts</c> as a fenced block, marked as the source's own text: control, format and
    /// bidirectional characters are removed, each keeps at most 4,000 characters and 100 lines, and at most 20 are shown.
    /// </remarks>
    [Experimental("TW009")]
    public IDictionary<string, string> PathLayouts { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>
/// Describes a shell in the files of the AgentVFS specification (agentvfs.org): a <c>VFS.md</c> with the paths the agent
/// can work in and a <c>SKILL.md</c> with the commands it can run.
/// </summary>
/// <remarks>
/// The text is only returned: the host decides whether the agent sees it, for example by writing it to <c>/VFS.md</c> with
/// <see cref="VirtualFileSystem.WriteAllText"/>. Descriptions that come from sources, servers or the host are treated as
/// untrusted: control, format and bidirectional characters are removed, line breaks become spaces, table cells escape
/// the characters that could start a new cell, a link, an image, HTML or code, and every cell, row count and table is capped.
/// </remarks>
[Experimental("TW008")]
public static class AgentVfsExtensions
{
    /// <summary>
    /// The most rows a table lists; the rest are counted in a closing line.
    /// </summary>
    public const int MaxRows = 1000;

    /// <summary>
    /// The most characters a table cell keeps; a longer one ends in an ellipsis.
    /// </summary>
    public const int MaxCellLength = 300;

    /// <summary>
    /// The most characters (UTF-16 code units) of rows a table holds; rows past that are counted in a closing line.
    /// </summary>
    public const int MaxLength = 128 * 1024;

    private const int MaxNameLength = 64;
    private const int MaxDescriptionLength = 1024;
    private const string CellEscapes = "\\|<>[]!`";
    private static readonly string[] s_yamlWords = ["true", "false", "null", "yes", "no", "on", "off", "y", "n"];

    /// <summary>
    /// Builds a <c>VFS.md</c> that describes the machine's root and every mount, with the host's descriptions.
    /// </summary>
    /// <param name="shell">The shell to describe.</param>
    /// <param name="options">The names and descriptions to use, or <see langword="null"/> for the defaults.</param>
    /// <returns>The Markdown text.</returns>
    public static string VfsMarkdown(this Shell shell, AgentVfsOptions? options = null)
    {
        options ??= new AgentVfsOptions();
        var rows = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["/"] = "This machine's own files, held in memory: an Ubuntu 24.04 layout. Changes here stay in the machine.",
        };
        foreach (var m in shell.Mounts)
        {
            rows[m.Path] = MountDescription(m);
        }

        foreach (var (path, description) in options.PathDescriptions)
        {
            rows[path.TrimEnd('/') is { Length: > 0 } p ? p : path] = description;
        }

        var sb = FrontMatter(options.VfsName, "virtual-filesystem", options.VfsDescription);
        sb.Append("# Virtual Filesystem\n\n");
        sb.Append("Each path below is in this machine; read it with the usual commands (ls, cat, find, grep).\n");
        sb.Append("Paths not listed are ordinary parts of the machine.\n\n");
        Table(sb, "Path", "Description", rows.Select(r => (r.Key, r.Value)));
        Layouts(sb, options.PathLayouts);
        return sb.ToString();
    }

    private const int MaxLayouts = 20, MaxLayoutLength = 4000, MaxLayoutLines = 100;

    private static void Layouts(StringBuilder sb, IDictionary<string, string> layouts)
    {
        var shown = layouts.Where(l => !string.IsNullOrWhiteSpace(l.Value)).OrderBy(l => l.Key, StringComparer.Ordinal).ToList();
        if (shown.Count == 0)
        {
            return;
        }

        sb.Append("\n## Layouts\n\nWhat each source says about how its files are organized. The text is the source's own, not checked.\n");
        foreach (var (path, text) in shown.Take(MaxLayouts))
        {
            var lines = text.Replace("\r\n", "\n").Split('\n').Take(MaxLayoutLines).Select(l => Clean(l, MaxLayoutLength, cell: false, keepIndent: true));
            var block = string.Join('\n', lines);
            if (block.Length > MaxLayoutLength)
            {
                block = block[..(char.IsHighSurrogate(block[MaxLayoutLength - 1]) ? MaxLayoutLength - 1 : MaxLayoutLength)];
            }
            // A fence longer than any run of backticks in the text, so the text can't close it.
            int run = 0, longest = 0;
            foreach (var c in block)
            {
                run = c == '`' ? run + 1 : 0;
                longest = Math.Max(longest, run);
            }

            var fence = new string('`', Math.Max(3, longest + 1));
            sb.Append("\n### ").Append(Clean(path, MaxCellLength, cell: true)).Append("\n\n").Append(fence).Append("text\n").Append(block).Append('\n').Append(fence).Append('\n');
        }

        if (shown.Count > MaxLayouts)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n{shown.Count - MaxLayouts} more not shown.\n");
        }
    }

    /// <summary>
    /// Builds a <c>SKILL.md</c> that lists every command the shell can run with its one-line summary: first the programs
    /// the host registered (tools, APIs, MCP servers), then the built-in commands, whose summaries come from the command
    /// specification.
    /// </summary>
    /// <param name="shell">The shell to describe.</param>
    /// <param name="options">The names and descriptions to use, or <see langword="null"/> for the defaults.</param>
    /// <returns>The Markdown text.</returns>
    public static string SkillMarkdown(this Shell shell, AgentVfsOptions? options = null)
    {
        options ??= new AgentVfsOptions();
        var app = shell.AppCommandNames().ToHashSet(StringComparer.Ordinal);
        var builtins = shell.Commands.Keys.Where(k => !app.Contains(k)).Order(StringComparer.Ordinal);
        var sb = FrontMatter(options.SkillName, "shell-commands", options.SkillDescription);
        sb.Append("# Commands\n\n");
        sb.Append("Run these in the bash tool. `<command> --help` prints a command's options, and `help` lists them all.\n\n");
        if (app.Count > 0)
        {
            sb.Append("## Programs added by the host\n\n");
            Table(sb, "Command", "Description", app.Order(StringComparer.Ordinal).Select(n => (n, shell.Commands[n].Description)));
            sb.Append('\n');
        }

        sb.Append("## Built-in commands\n\n");
        Table(sb, "Command", "Description", builtins.Select(n => (n, shell.Commands[n].Description)));
        return sb.ToString();
    }

    private static string MountDescription(MountInfo m)
    {
        var what = m.Mode switch
        {
            MountMode.ReadOnly => "read-only",
            MountMode.Staged => "writable; changes wait until the host applies them",
            _ => "writable; changes are written to the source after every command",
        };
        // Never the error's text: it is the source's own message, for the host only.
        var holds = m.Description is { } d && Clean(d, 150, cell: false) is { Length: > 0 } c ? $" ({c})" : "";
        return $"Mounted {m.Type} source {m.Id}{holds}: {what}" + (m.Error is null ? "." : "; unavailable right now.");
    }

    private static StringBuilder FrontMatter(string name, string fallback, string description)
    {
        var n = new StringBuilder();
        foreach (var c in (name ?? "").ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                n.Append(c);
            }
            else if (n.Length > 0 && n[^1] != '-')
            {
                n.Append('-');
            }
        }
        var clean = n.ToString(0, Math.Min(n.Length, MaxNameLength)).Trim('-');
        clean = clean.Length > 0 ? clean : fallback;
        // A name YAML would read as a number or a boolean is quoted, so it stays a string.
        clean = char.IsAsciiLetter(clean[0]) && !s_yamlWords.Contains(clean) ? clean : Quoted(clean);
        var d = Clean(description, MaxDescriptionLength, cell: false);
        return new StringBuilder()
            .Append("---\nname: ").Append(clean)
            .Append("\ndescription: ").Append(Quoted(d)).Append("\n---\n\n");
    }

    // A double-quoted YAML string; Clean has already removed the control characters that would need other escapes.
    private static string Quoted(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static void Table(StringBuilder sb, string key, string value, IEnumerable<(string Key, string Value)> rows)
    {
        sb.Append("| ").Append(key).Append(" | ").Append(value).Append(" |\n|---|---|\n");
        int shown = 0, left = 0;
        int start = sb.Length;
        foreach (var (k, v) in rows)
        {
            if (shown >= MaxRows || sb.Length - start >= MaxLength)
            {
                left++;
                continue;
            }

            sb.Append("| ").Append(Clean(k, MaxCellLength, cell: true)).Append(" | ").Append(Clean(v, MaxCellLength, cell: true)).Append(" |\n");
            shown++;
        }
        if (left > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n{left} more not listed.\n");
        }
    }

    /// <summary>
    /// Makes untrusted text safe for one line of Markdown: whitespace runs become one space; control, format (bidirectional,
    /// zero-width), private-use and unassigned characters go; at most <paramref name="max"/> characters stay, the last an
    /// ellipsis when text was cut; and in a table cell the characters that could make a link, an image, HTML, code or a new
    /// cell are escaped with <c>\</c>.
    /// </summary>
    internal static string Clean(string? text, int max, bool cell, bool keepIndent = false)
    {
        var parts = new List<string>(); // One per character kept, with its escape.
        bool space = false;
        if (keepIndent)
        {
            // A layout line keeps its leading spaces (a tree's indentation), at most 40.
            var t = text ?? "";
            int indent = 0;
            while (indent < t.Length && indent < 40 && t[indent] == ' ')
            {
                indent++;
            }

            parts.AddRange(Enumerable.Repeat(" ", indent));
            text = t[indent..];
        }

        foreach (var r in (text ?? "").EnumerateRunes())
        {
            if (parts.Count > max)
            {
                break;
            }

            if (Rune.IsWhiteSpace(r))
            {
                space = parts.Count > 0;
                continue;
            }

            if (Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate)
            {
                continue;
            }

            if (space)
            {
                parts.Add(" ");
                space = false;
            }
            var c = r.ToString();
            parts.Add(cell && c.Length == 1 && CellEscapes.Contains(c[0]) ? "\\" + c : c);
        }
        if (parts.Count > max)
        {
            parts = [.. parts.Take(max - 1)];
            if (parts.Count > 0 && parts[^1] == " ")
            {
                parts.RemoveAt(parts.Count - 1);
            }

            parts.Add("…");
        }
        return string.Concat(parts);
    }
}

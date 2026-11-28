// Copyright (c) Grant Miller. Licensed under the MIT License.

// What one look at the page found (docs/browser.md): Playwright's accessibility snapshot read into nodes, the interactive
// nodes named as directories under elements/, and the overview that tree.txt shows.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Topwater.Connectors;

namespace Topwater.Browser;

/// <summary>
/// One line of the accessibility snapshot: its depth, role, accessible name, [attributes] and the text after the colon.
/// </summary>
internal sealed record AriaNode(int Depth, string Role, string? Name, string Attrs, string? Value, int Parent);

/// <summary>
/// An interactive element: its directory, and how to find it again (its role, exact name, and which of the elements with both).
/// </summary>
internal sealed class PageElement(string dir, string role, string name, int nth, int node)
{
    public string Dir { get; } = dir;
    public string Role { get; } = role;
    public string Name { get; } = name;
    public int Nth { get; } = nth;
    public int Node { get; } = node;
    public int? FileIndex { get; init; } // For a file field, which input[type=file] it is (shown or not); it has upload/.
    public bool File => this.FileIndex != null;
    public bool Password { get; set; }   // Its value is never shown.
}

internal sealed class PageTree
{
    // The roles an agent acts on; each element with one becomes a directory under elements/.
    internal static readonly HashSet<string> Interactive = ["button", "link", "textbox", "searchbox", "checkbox", "radio", "switch", "combobox",
        "listbox", "option", "slider", "spinbutton", "tab", "menuitem", "menuitemcheckbox", "menuitemradio", "treeitem"];
    internal static readonly HashSet<string> HasValue = ["textbox", "searchbox", "combobox", "slider", "spinbutton", "listbox"];
    internal static readonly HashSet<string> HasOptions = ["combobox", "listbox"];
    internal static readonly HashSet<string> HasChecked = ["checkbox", "radio", "switch", "menuitemcheckbox", "menuitemradio"];
    internal const int MaxLines = 50_000;  // The most snapshot lines read.
    internal const int MaxName = 1000;     // The most characters of a name kept.
    internal const int SlugChars = 60;     // The most characters of a name used in a directory name.

    public static readonly PageTree Empty = new([], 0);

    public List<AriaNode> Nodes { get; }
    public List<PageElement> Elements { get; } = [];
    public Dictionary<string, PageElement> ByDir { get; } = new(StringComparer.Ordinal);
    public int Left { get; private set; } // The interactive elements past the limit, which are not under elements/.
    public List<string> Forms { get; init; } = [];

    public PageTree(List<AriaNode> nodes, int maxElements)
    {
        this.Nodes = nodes;
        var seen = new Dictionary<(string, string), int>();
        var found = new List<(string Base, string Role, string Name, int Nth, int Node)>();
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (!Interactive.Contains(n.Role) || n.Role == "option" && this.Ancestor(i, "combobox"))
            {
                continue; // A select's options go in its options file.
            }

            var name = n.Name ?? "";
            int nth = seen.GetValueOrDefault((n.Role, name));
            seen[(n.Role, name)] = nth + 1;
            if (found.Count >= maxElements) { this.Left++; continue; }
            var slug = Slug(name);
            found.Add((slug.Length == 0 ? n.Role : $"{n.Role}-{slug}", n.Role, name, nth, i));
        }
        var dirs = ConnectorCommon.Unique(found.Select(f => f.Base));
        for (int k = 0; k < found.Count; k++)
        {
            var e = new PageElement(dirs[k], found[k].Role, found[k].Name, found[k].Nth, found[k].Node);
            this.Elements.Add(e);
            this.ByDir[e.Dir] = e;
        }
    }

    /// <summary>
    /// Adds the file fields (their labels in page order) as file-&lt;label&gt;. Pages often hide the real input behind a
    /// styled button, so the fields come from the page's inputs, not the accessibility snapshot.
    /// </summary>
    public void AddFiles(IReadOnlyList<string> labels)
    {
        var dirs = ConnectorCommon.Unique(labels.Select(l => Slug(l) is { Length: > 0 } s ? $"file-{s}" : "file"));
        for (int i = 0; i < labels.Count; i++)
        {
            var e = new PageElement(dirs[i], "file", labels[i], 0, -1) { FileIndex = i };
            this.Elements.Add(e);
            this.ByDir[e.Dir] = e;
        }
    }

    private bool Ancestor(int i, string role)
    {
        for (int p = this.Nodes[i].Parent; p >= 0; p = this.Nodes[p].Parent)
        {
            if (this.Nodes[p].Role == role)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the names of the option nodes below a node.
    /// </summary>
    public IEnumerable<string> OptionsOf(int node)
    {
        for (int i = node + 1; i < this.Nodes.Count && this.Nodes[i].Depth > this.Nodes[node].Depth; i++)
        {
            if (this.Nodes[i].Role == "option")
            {
                yield return this.Nodes[i].Name ?? "";
            }
        }
    }

    /// <summary>
    /// Makes a directory name from a name: its lower-case letters and digits, with each run of other characters as one "-",
    /// at most <see cref="SlugChars"/> characters long.
    /// </summary>
    public static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var r in name.ToLowerInvariant().EnumerateRunes())
        {
            if (sb.Length >= SlugChars)
            {
                break;
            }

            if (Rune.IsLetterOrDigit(r))
            {
                sb.Append(r.ToString());
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }
        return sb.ToString().Trim('-');
    }

    /// <summary>
    /// Renders the overview: one line per node, indented by depth, with each element followed by its directory. Password
    /// field values are hidden, and the text is cut at <paramref name="maxBytes"/>.
    /// </summary>
    public string Render(int maxBytes)
    {
        var at = this.Elements.ToDictionary(e => e.Node);
        var sb = new StringBuilder();
        int bytes = 0;
        for (int i = 0; i < this.Nodes.Count; i++)
        {
            var n = this.Nodes[i];
            if (n.Role.StartsWith('/'))
            {
                continue; // Properties such as /url are skipped; href shows them.
            }

            var line = new StringBuilder().Append(' ', n.Depth * 2).Append(n.Role);
            if (n.Name != null)
            {
                line.Append(' ').Append(JsonSerializer.Serialize(n.Name, Json.Options));
            }

            if (n.Attrs.Length > 0)
            {
                line.Append(' ').Append(n.Attrs);
            }

            at.TryGetValue(i, out var e);
            if (n.Value is { Length: > 0 } v)
            {
                line.Append(": ").Append(e?.Password == true ? "********" : v);
            }

            if (e != null)
            {
                line.Append("  -> elements/").Append(e.Dir);
            }

            var text = line.Append('\n').ToString();
            bytes += Encoding.UTF8.GetByteCount(text);
            if (bytes > maxBytes) { sb.Append("[the rest of the page is left out]\n"); break; }
            sb.Append(text);
        }
        if (this.Left > 0)
        {
            sb.Append($"[{this.Left} more interactive elements are not under elements/]\n");
        }

        return sb.ToString();
    }

    // ---------- reading the snapshot ----------

    /// <summary>
    /// Reads Playwright's YAML snapshot: lines of the form "- role "name" [attrs]: text", indented two spaces a level, with a
    /// line quoted as a whole when it holds characters YAML would misread.
    /// </summary>
    public static List<AriaNode> Parse(string yaml)
    {
        var nodes = new List<AriaNode>();
        var stack = new List<int>(); // The last node at each depth.
        foreach (var raw in yaml.Split('\n'))
        {
            if (nodes.Count >= MaxLines)
            {
                break;
            }

            int indent = 0;
            while (indent < raw.Length && raw[indent] == ' ')
            {
                indent++;
            }

            if (!raw.AsSpan(indent).StartsWith("- "))
            {
                continue;
            }

            int depth = indent / 2;
            var rest = raw[(indent + 2)..].TrimEnd('\r');
            string key, tail;
            if (rest.StartsWith('\'') && Quoted(rest, '\'') is var (k1, t1))
            {
                (key, tail) = (k1, t1);
            }
            else if (rest.StartsWith('"') && Quoted(rest, '"') is var (k2, t2))
            {
                (key, tail) = (k2, t2);
            }
            else
            {
                int colon = rest.IndexOf(": ", StringComparison.Ordinal);
                if (colon < 0 && rest.EndsWith(':'))
                {
                    colon = rest.Length - 1;
                }

                (key, tail) = colon < 0 ? (rest, "") : (rest[..colon], rest[colon..]);
            }
            var value = tail.StartsWith(": ") ? Unquote(tail[2..].Trim()) : null;
            var (role, name, attrs) = Key(key);
            if (role.Length == 0)
            {
                continue;
            }

            while (stack.Count > depth)
            {
                stack.RemoveAt(stack.Count - 1);
            }

            int parent = stack.Count > 0 ? stack[^1] : -1;
            if (stack.Count < depth)
            {
                depth = stack.Count; // On a jump in depth, the node goes under the last node.
            }

            nodes.Add(new AriaNode(depth, role, name is { Length: > MaxName } ? name[..MaxName] : name, attrs, value is { Length: > MaxName } ? value[..MaxName] : value, parent));
            stack.Add(nodes.Count - 1);
        }
        return nodes;
    }

    /// <summary>
    /// Reads a YAML-quoted key at the start of <paramref name="s"/>, and what follows it.
    /// </summary>
    /// <returns>The key and the rest, or <see langword="null"/> when the quote doesn't close.</returns>
    private static (string Key, string Tail)? Quoted(string s, char q)
    {
        var sb = new StringBuilder();
        for (int i = 1; i < s.Length; i++)
        {
            char c = s[i];
            if (q == '\'' && c == '\'')
            {
                if (i + 1 < s.Length && s[i + 1] == '\'') { sb.Append('\''); i++; continue; }
                return (sb.ToString(), s[(i + 1)..]);
            }
            if (q == '"' && c == '\\' && i + 1 < s.Length) { sb.Append(c).Append(s[++i]); continue; }
            if (q == '"' && c == '"')
            {
                return (Json.String("\"" + sb + "\"") ?? sb.ToString(), s[(i + 1)..]);
            }

            sb.Append(c);
        }
        return null;
    }

    /// <summary>
    /// Splits a key into its role, "name" (a JSON string) and [attributes].
    /// </summary>
    private static (string Role, string? Name, string Attrs) Key(string key)
    {
        int sp = key.IndexOf(' ');
        var role = sp < 0 ? key : key[..sp];
        if (sp < 0)
        {
            return (role, null, "");
        }

        var rest = key[(sp + 1)..];
        string? name = null;
        if (rest.StartsWith('"'))
        {
            int i = 1;
            for (; i < rest.Length && rest[i] != '"'; i++)
            {
                if (rest[i] == '\\')
                {
                    i++;
                }
            }

            name = Json.String(rest[..Math.Min(i + 1, rest.Length)]);
            rest = i + 1 < rest.Length ? rest[(i + 1)..].TrimStart() : "";
        }
        return (role, name, rest.StartsWith('[') ? rest : "");
    }

    private static string Unquote(string v) =>
        v.Length >= 2 && v[0] == '"' && v[^1] == '"' ? Json.String(v) ?? v
        : v.Length >= 2 && v[0] == '\'' && v[^1] == '\'' ? v[1..^1].Replace("''", "'") : v;

    internal static class Json
    {
        public static readonly JsonSerializerOptions Options = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static string? String(string quoted)
        {
            try { return JsonSerializer.Deserialize<string>(quoted); }
            catch (JsonException) { return null; }
        }
    }
}

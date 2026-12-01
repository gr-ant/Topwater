// Copyright (c) Grant Miller. Licensed under the MIT License.

// Brace expansion and globbing. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Topwater.Parsing;

namespace Topwater;

// ---------- brace expansion ----------

/// <summary>
/// Brace expansion: a{b,c}d, {1..10}, {01..05}, {a..e} and {0..10..2}. A brace may span an expansion, as in {$x,y}.
/// </summary>
internal static class Brace
{
    private const int MaxItems = 10_000;
    // Each level of {a,{a,...}} copies the whole word, so nesting alone would be quadratic in memory and time.
    private const long MaxChars = 1L << 24;
    private const char Placeholder = '';

    public static IEnumerable<Word> Expand(Word w)
    {
        if (!w.Parts.Any(p => p is LiteralPart { Quoted: false } l && l.Text.Contains('{')))
        {
            return [w];
        }
        // Everything but unquoted text becomes one placeholder character, so the braces work on plain text.
        var text = new StringBuilder();
        var opaque = new List<WordPart>();
        foreach (var p in w.Parts)
        {
            if (p is LiteralPart { Quoted: false } l)
            {
                text.Append(l.Text);
            }
            else { text.Append((char)(Placeholder + opaque.Count)); opaque.Add(p); }
        }

        if (opaque.Count > 0x1000)
        {
            return [w];
        }

        long chars = 0;
        var results = ExpandText(text.ToString(), ref chars);
        return results.Count == 1 && results[0] == text.ToString() ? [w] : results.Select(t => Rebuild(t, opaque));
    }

    private static Word Rebuild(string text, List<WordPart> opaque)
    {
        var parts = new List<WordPart>();
        var lit = new StringBuilder();
        foreach (var c in text)
        {
            if (c < Placeholder || c >= Placeholder + opaque.Count) { lit.Append(c); continue; }
            if (lit.Length > 0) { parts.Add(new LiteralPart(lit.ToString(), false)); lit.Clear(); }
            parts.Add(opaque[c - Placeholder]);
        }
        if (lit.Length > 0 || parts.Count == 0)
        {
            parts.Add(new LiteralPart(lit.ToString(), false));
        }

        return new Word(parts);
    }

    private static List<string> ExpandText(string text, ref long chars)
    {
        for (int open = text.IndexOf('{'); open >= 0; open = text.IndexOf('{', open + 1))
        {
            int close = FindClose(text, open);
            if (close < 0)
            {
                continue;
            }

            var alts = Alternatives(text[(open + 1)..close]);
            if (alts == null)
            {
                continue;
            }

            var results = new List<string>();
            foreach (var alt in alts)
            {
                if ((chars += text.Length) > MaxChars)
                {
                    throw new ShellException(CommandSpec.Diagnostics.BraceTooMany);
                }

                results.AddRange(ExpandText(text[..open] + alt + text[(close + 1)..], ref chars));
                if (results.Count > MaxItems)
                {
                    throw new ShellException(CommandSpec.Diagnostics.BraceTooMany);
                }
            }
            return results;
        }
        return [text];
    }

    private static int FindClose(string s, int open)
    {
        int depth = 0;
        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == '{')
            {
                depth++;
            }
            else if (s[i] == '}' && --depth == 0)
            {
                return i;
            }
        }
        return -1;
    }

    private static readonly Regex s_numberRange = new(@"^(-?\d+)\.\.(-?\d+)(?:\.\.(-?\d+))?$");
    private static readonly Regex s_letterRange = new(@"^([a-zA-Z])\.\.([a-zA-Z])(?:\.\.(-?\d+))?$");

    private static List<string>? Alternatives(string inner)
    {
        var m = s_numberRange.Match(inner);
        if (m.Success)
        {
            long a = long.Parse(m.Groups[1].Value), b = long.Parse(m.Groups[2].Value);
            long step = m.Groups[3].Success ? Math.Abs(long.Parse(m.Groups[3].Value)) : 1;
            if (step == 0)
            {
                step = 1;
            }

            bool pad = m.Groups[1].Value.TrimStart('-').StartsWith('0') && m.Groups[1].Value.Length > 1
                       || m.Groups[2].Value.TrimStart('-').StartsWith('0') && m.Groups[2].Value.Length > 1;
            int width = Math.Max(m.Groups[1].Value.Length, m.Groups[2].Value.Length);
            if (Math.Abs(b - a) / step > MaxItems)
            {
                throw new ShellException(CommandSpec.Diagnostics.BraceTooMany);
            }

            var list = new List<string>();
            for (long v = a; a <= b ? v <= b : v >= b; v += a <= b ? step : -step)
            {
                list.Add(pad ? v.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0') : v.ToString(CultureInfo.InvariantCulture));
            }

            return list;
        }
        m = s_letterRange.Match(inner);
        if (m.Success)
        {
            char a = m.Groups[1].Value[0], b = m.Groups[2].Value[0];
            int step = m.Groups[3].Success ? Math.Max(1, Math.Abs(int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture))) : 1;
            var list = new List<string>();
            for (int c = a; a <= b ? c <= b : c >= b; c += a <= b ? step : -step)
            {
                list.Add(((char)c).ToString());
            }

            return list;
        }
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '{')
            {
                depth++;
            }
            else if (inner[i] == '}')
            {
                depth--;
            }
            else if (inner[i] == ',' && depth == 0) { parts.Add(inner[start..i]); start = i + 1; }
        }
        parts.Add(inner[start..]);
        return parts.Count < 2 ? null : parts;
    }
}

// ---------- globbing ----------

internal static class Glob
{
    public static bool HasWildcard(string s) => s.IndexOfAny(['*', '?', '[']) >= 0 || s.Contains("@(") || s.Contains("+(") || s.Contains("!(");

    public static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s) { if (c is '*' or '?' or '[' or ']' or '\\' or '(' or ')' or '|' or '@' or '!' or '+') { sb.Append('\\'); } sb.Append(c); }
        return sb.ToString();
    }

    private static bool HasUnescapedWildcard(string seg)
    {
        for (int i = 0; i < seg.Length; i++)
        {
            if (seg[i] == '\\') { i++; continue; }
            if (seg[i] is '*' or '?' or '[' || seg[i] is '@' or '+' or '!' && i + 1 < seg.Length && seg[i + 1] == '(')
            {
                return true;
            }
        }
        return false;
    }

    private static string Unescape(string seg) => Regex.Replace(seg, @"\\(.)", "$1");

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, RegexOptions), Regex> s_cache = new();

    /// <summary>
    /// The longest pattern the cache keeps (4,096 characters). The cache is shared by every shell in the process and
    /// outlives the call, so a call that matched many large patterns would otherwise leave them all in memory, outside any
    /// call's limits; a pattern that long is rare enough that building it each time costs little.
    /// </summary>
    internal const int MaxCachedPattern = 4096;

    /// <summary>
    /// Returns a regex that is built once per pattern. Patterns repeat (a case in a loop), so building one per match would
    /// dominate the cost. Patterns longer than <see cref="MaxCachedPattern"/> are built each time and not kept.
    /// </summary>
    public static Regex Cached(string pattern, RegexOptions options, TimeSpan? timeout = null)
    {
        if (pattern.Length > MaxCachedPattern)
        {
            return new Regex(pattern, options, timeout ?? Shell.RegexTimeout);
        }

        if (s_cache.TryGetValue((pattern, options), out var re))
        {
            return re;
        }

        if (s_cache.Count >= 1024)
        {
            s_cache.Clear();
        }

        return s_cache[(pattern, options)] = new Regex(pattern, options, timeout ?? Shell.RegexTimeout);
    }

    /// <summary>
    /// Converts a glob pattern to an anchored regex.
    /// </summary>
    /// <param name="pattern">The glob pattern.</param>
    /// <param name="ignoreCase">Whether the match ignores case.</param>
    /// <param name="slashes"><see langword="true"/> for case, [[ ]] and ${x%pat} matching, where * also matches '/'.</param>
    public static Regex ToRegex(string pattern, bool ignoreCase = false, bool slashes = false) =>
        Cached("^" + ToRegexBody(pattern, slashes) + @"\z", (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.Singleline);

    public static string ToRegexBody(string pattern, bool slashes = false)
    {
        var sb = new StringBuilder();
        int i = 0;
        Body(pattern, ref i, sb, slashes, inGroup: false, depth: 0);
        return sb.ToString();
    }

    /// <summary>
    /// Translates the pattern starting at <paramref name="i"/>, stopping at an unescaped | or ) when inside an extglob group.
    /// </summary>
    private static void Body(string p, ref int i, StringBuilder sb, bool slashes, bool inGroup, int depth)
    {
        // One call per level of @(@(...)): deep nesting would overflow the stack, which ends the process.
        if (depth > 100)
        {
            throw new LimitExceeded(CommandSpec.Diagnostics.PatternNested, "nesting");
        }

        CallBudget.CheckStack(static () => new LimitExceeded(CommandSpec.Diagnostics.PatternNested, "nesting"));

        string any = slashes ? "." : "[^/]";
        for (; i < p.Length; i++)
        {
            char c = p[i];
            if (inGroup && c is '|' or ')')
            {
                return;
            }

            if (c is '@' or '!' or '*' or '+' or '?' && i + 1 < p.Length && p[i + 1] == '(' && GroupEnd(p, i + 1) >= 0)
            {
                // Extglob: @(a|b) is one of, *(..) any number, +(..) at least one, ?(..) optional, and !(..) anything else.
                i += 2;
                var alternatives = new List<string>();
                while (true)
                {
                    var alt = new StringBuilder();
                    Body(p, ref i, alt, slashes, inGroup: true, depth + 1);
                    alternatives.Add(alt.ToString());
                    if (i >= p.Length || p[i] == ')')
                    {
                        break;
                    }

                    i++; // Step past the '|'.
                }
                var group = "(?:" + string.Join('|', alternatives) + ")";
                // shortcut: !(..) is exact only at the end of a pattern (rm !(*.txt)); make it a real complement if agents nest it.
                sb.Append(c switch { '@' => group, '*' => group + "*", '+' => group + "+", '?' => group + "?", _ => $"(?:(?!{group}\\z){any}*)" });
                continue;
            }
            switch (c)
            {
                case '\\' when i + 1 < p.Length: sb.Append(Regex.Escape(p[++i].ToString())); break;
                case '*': sb.Append(any).Append('*'); break;
                case '?': sb.Append(any); break;
                case '[' when BracketEnd(p, i) is var close and > 0:
                    sb.Append(Bracket(p[(i + 1)..close]));
                    i = close;
                    break;
                default: sb.Append(Regex.Escape(c.ToString())); break;
            }
        }
    }

    /// <summary>
    /// Finds the ')' that closes the extglob group opening at <paramref name="i"/>.
    /// </summary>
    /// <returns>The index of the ')', or -1 when there is none.</returns>
    private static int GroupEnd(string p, int i)
    {
        int depth = 0;
        for (; i < p.Length; i++)
        {
            if (p[i] == '\\') { i++; continue; }
            if (p[i] == '(')
            {
                depth++;
            }
            else if (p[i] == ')' && --depth == 0)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Finds the ']' that closes the bracket expression opening at <paramref name="i"/>, allowing []...] and [[:class:]].
    /// </summary>
    /// <returns>The index of the ']', or -1 when there is none.</returns>
    private static int BracketEnd(string p, int i)
    {
        int k = i + 1;
        if (k < p.Length && p[k] is '!' or '^')
        {
            k++;
        }

        if (k < p.Length && p[k] == ']')
        {
            k++;
        }

        for (; k < p.Length; k++)
        {
            if (p[k] == '[' && k + 1 < p.Length && p[k + 1] is ':' or '.' or '=')
            {
                int e = p.IndexOf(p[k + 1] + "]", k + 2, StringComparison.Ordinal);
                if (e < 0)
                {
                    return -1;
                }

                k = e + 1;
                continue;
            }
            if (p[k] == '\\') { k++; continue; }
            if (p[k] == ']')
            {
                return k;
            }
        }
        return -1;
    }

    private static string Bracket(string inner)
    {
        var sb = new StringBuilder("[");
        int k = 0;
        if (inner.Length > 0 && inner[0] is '!' or '^') { sb.Append('^'); k = 1; }
        for (; k < inner.Length; k++)
        {
            char c = inner[k];
            if (c == '[' && k + 1 < inner.Length && inner[k + 1] == ':' && inner.IndexOf(":]", k + 2, StringComparison.Ordinal) is var e and >= 0)
            {
                sb.Append(Builtins.PosixClasses.GetValueOrDefault(inner[(k + 2)..e], ""));
                k = e + 1;
                continue;
            }
            if (c == '\\' && k + 1 < inner.Length)
            {
                c = inner[++k];
            }

            if (c is '\\' or '[' or ']' or '^')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }
        return sb.Append(']').ToString();
    }

    /// <summary>
    /// Matches a glob pattern against the virtual file system.
    /// </summary>
    /// <returns>The matching paths, in the same form (relative or absolute) as the pattern.</returns>
    public static List<string> Expand(Shell shell, string pattern)
    {
        bool absolute = pattern.StartsWith('/');
        var current = new List<(string Abs, string Display)> { (absolute ? "/" : shell.Cwd, absolute ? "/" : "") };
        bool dotglob = shell.Shopts.Contains("dotglob"), globstar = shell.Shopts.Contains("globstar");
        var segs = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int k = 0; k < segs.Length; k++)
        {
            var seg = segs[k];
            var next = new List<(string, string)>();
            if (seg == "**" && globstar) // Zero or more directories; as the last segment, every file and directory below.
            {
                bool last = !pattern.EndsWith('/') && k == segs.Length - 1;
                var queue = new Queue<(string Abs, string Display)>(current);
                while (queue.Count > 0)
                {
                    var (abs, display) = queue.Dequeue();
                    bool isBase = current.Contains((abs, display));
                    if (!last)
                    {
                        next.Add((abs, display));
                    }
                    else if (display.Length > 0 && isBase)
                    {
                        next.Add((abs, Join(display, ""))); // Bash lists the base itself as "dir/".
                    }

                    if (shell.Fs.IsDirectory(abs) && shell.Fs.CanRead(abs))
                    {
                        foreach (var name in shell.Fs.List(abs))
                        {
                            var child = VirtualFileSystem.Normalize(abs, name);
                            if (!dotglob && name.StartsWith('.'))
                            {
                                continue;
                            }

                            if (shell.Fs.IsDirectory(child, follow: false))
                            {
                                queue.Enqueue((child, Join(display, name))); // Like bash, ** does not follow links.
                            }
                            else if (last)
                            {
                                next.Add((child, Join(display, name)));
                            }
                        }
                        if (last && !isBase)
                        {
                            next.Add((abs, display));
                        }
                    }
                }
                current = next;
                continue;
            }
            foreach (var (abs, display) in current)
            {
                if (!shell.Fs.IsDirectory(abs) || !shell.Fs.CanRead(abs))
                {
                    continue;
                }

                if (seg is "." or "..") { next.Add((VirtualFileSystem.Normalize(abs, seg), Join(display, seg))); continue; }
                if (HasUnescapedWildcard(seg))
                {
                    var re = ToRegex(seg, shell.Shopts.Contains("nocaseglob"));
                    foreach (var name in shell.Fs.List(abs))
                    {
                        if (re.IsMatch(name) && (!name.StartsWith('.') || seg.StartsWith('.') || dotglob))
                        {
                            next.Add((VirtualFileSystem.Normalize(abs, name), Join(display, name)));
                        }
                    }
                }
                else
                {
                    var name = Unescape(seg);
                    var child = VirtualFileSystem.Normalize(abs, name);
                    if (shell.Fs.Exists(child, follow: false))
                    {
                        next.Add((child, Join(display, name)));
                    }
                }
            }
            current = next;
        }
        if (pattern.EndsWith('/')) // `echo */` lists directories only.
        {
            return current.Where(c => c.Display.Length > 0 && shell.Fs.IsDirectory(c.Abs))
                .Select(c => c.Display == "/" ? "/" : c.Display + "/").Order(StringComparer.Ordinal).ToList();
        }

        return current.Select(c => c.Display).Where(d => d.Length > 0).Order(StringComparer.Ordinal).ToList();
    }

    private static string Join(string display, string name) => display switch { "" => name, "/" => "/" + name, _ => display + "/" + name };
}

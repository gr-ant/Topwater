// Copyright (c) Grant Miller. Licensed under the MIT License.

// The printf formatter, strftime and backslash escapes. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Topwater;

internal static partial class Builtins
{
    /// <summary>
    /// Expands backslash escapes: <c>\n</c>, <c>\t</c> and the like, <c>\xHH</c>, and octal (<c>\NNN</c>, or
    /// <c>\0NNN</c> for <c>echo -e</c>).
    /// </summary>
    internal static string Unescape(string s, bool keepUnknown = false, bool echo = false)
    {
        var sb = new StringBuilder();
        static bool IsOct(char c) => c is >= '0' and <= '7';
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
            char n = s[i + 1];
            if (IsOct(n) && (!echo || n == '0'))
            {
                int j = echo ? i + 2 : i + 1, k = j;
                while (k < s.Length && k < j + 3 && IsOct(s[k]))
                {
                    k++;
                }

                sb.Append(ByteChar((k > j ? Convert.ToInt32(s[j..k], 8) : 0) & 0xFF));
                i = k - 1;
            }
            else if (n == 'x' && i + 2 < s.Length && Uri.IsHexDigit(s[i + 2]))
            {
                int k = i + 2;
                while (k < s.Length && k < i + 4 && Uri.IsHexDigit(s[k]))
                {
                    k++;
                }

                sb.Append(ByteChar(Convert.ToInt32(s[(i + 2)..k], 16)));
                i = k - 1;
            }
            else
            {
                i++;
                var known = n switch
                {
                    'n' => "\n",
                    't' => "\t",
                    'r' => "\r",
                    '\\' => "\\",
                    'a' => "\a",
                    'b' => "\b",
                    'f' => "\f",
                    'v' => "\v",
                    'e' => "\u001b",
                    '"' => "\"",
                    _ => null,
                };
                sb.Append(known ?? (keepUnknown ? "\\" + n : n.ToString()));
            }
        }
        return ByteText.Rejoin(sb.ToString());
    }

    /// <summary>
    /// Turns a byte value into a character: ASCII stays as it is, and 0x80-0xff becomes the escaped raw byte
    /// (<see cref="ByteText"/>), so that <c>printf '\xd5'</c> writes a single byte.
    /// </summary>
    private static char ByteChar(int b) => b < 0x80 ? (char)b : (char)(0xDC00 + b);

    private static readonly string[] s_dayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    private static readonly string[] s_monthNames = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    /// <summary>
    /// Formats a time with GNU date's format directives: the common ones, with the <c>-</c> flag for no padding.
    /// </summary>
    /// <param name="t">The time to format, in UTC.</param>
    /// <param name="fmt">The format string.</param>
    /// <returns>The formatted time.</returns>
    internal static string Strftime(DateTime t, string fmt)
    {
        var sb = new StringBuilder();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        for (int i = 0; i < fmt.Length;)
        {
            if (fmt[i] != '%' || i + 1 >= fmt.Length) { sb.Append(fmt[i++]); continue; }
            // %:z is +hh:mm, %::z is +hh:mm:ss and %:::z is +hh (the clock is UTC).
            int colons = 0;
            while (i + 1 + colons < fmt.Length && fmt[i + 1 + colons] == ':')
            {
                colons++;
            }

            if (colons is > 0 and <= 3 && i + 1 + colons < fmt.Length && fmt[i + 1 + colons] == 'z')
            {
                sb.Append(colons switch { 1 => "+00:00", 2 => "+00:00:00", _ => "+00" });
                i += colons + 2;
                continue;
            }
            bool noPad = fmt[i + 1] == '-' && i + 2 < fmt.Length;
            char d = noPad ? fmt[i + 2] : fmt[i + 1];
            i += noPad ? 3 : 2;
            int hour12 = t.Hour % 12 == 0 ? 12 : t.Hour % 12;
            (int Value, int Width)? num = d switch
            {
                'Y' => (t.Year, 4),
                'm' => (t.Month, 2),
                'd' => (t.Day, 2),
                'e' => (t.Day, -2),
                'H' => (t.Hour, 2),
                'k' => (t.Hour, -2),
                'I' => (hour12, 2),
                'l' => (hour12, -2),
                'M' => (t.Minute, 2),
                'S' => (t.Second, 2),
                'y' => (t.Year % 100, 2),
                'j' => (t.DayOfYear, 3),
                'u' => (t.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)t.DayOfWeek, 1),
                'w' => ((int)t.DayOfWeek, 1),
                _ => null,
            };
            if (num is var (value, width))
            {
                var text = value.ToString(inv);
                sb.Append(noPad ? text : text.PadLeft(Math.Abs(width), width > 0 ? '0' : ' '));
                continue;
            }
            sb.Append(d switch
            {
                'F' => t.ToString("yyyy-MM-dd", inv),
                'T' => t.ToString("HH:mm:ss", inv),
                'D' => t.ToString("MM/dd/yy", inv),
                'R' => t.ToString("HH:mm", inv),
                'a' => s_dayNames[(int)t.DayOfWeek][..3],
                'A' => s_dayNames[(int)t.DayOfWeek],
                'b' or 'h' => s_monthNames[t.Month - 1][..3],
                'B' => s_monthNames[t.Month - 1],
                'p' => t.Hour < 12 ? "AM" : "PM",
                's' => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(inv),
                'N' => ((t.Ticks % TimeSpan.TicksPerSecond) * 100).ToString("000000000", inv),
                'Z' => "UTC",
                'z' => "+0000",
                'n' => "\n",
                't' => "\t",
                '%' => "%",
                'c' => Strftime(t, "%a %b %e %H:%M:%S %Y"),
                _ => "%" + (noPad ? "-" : "") + d,
            });
        }
        return sb.ToString();
    }
}

internal static class Printf
{
    private static readonly System.Text.RegularExpressions.Regex s_spec = new(@"%([-0 +#]*)(\*|\d*)(?:\.(\*|\d*))?(?:\(([^)]*)\))?([sdiufxXoceEgGbqT%])");
    private static readonly System.Text.RegularExpressions.Regex s_shellSafe = new(@"^[A-Za-z0-9_./+:,=@%^-]+$");
    private static readonly System.Globalization.CultureInfo s_inv = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>
    /// Parses a printf integer argument as bash does: <c>0x1f</c>, <c>017</c> (octal) or <c>'c</c> (a character code).
    /// </summary>
    internal static (long Value, bool Valid) CInteger(string s)
    {
        var t = s.Trim();
        if (t.Length > 0 && t[0] is '\'' or '"')
        {
            return (t.Length > 1 ? t[1] : 0, true);
        }

        var m = System.Text.RegularExpressions.Regex.Match(t, "^[+-]?(0[xX][0-9a-fA-F]+|0[0-7]*|[1-9][0-9]*)");
        if (!m.Success)
        {
            return (0, t.Length == 0);
        }

        var body = m.Groups[1].Value;
        long v;
        try
        {
            v = body.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(body[2..], 16)
                : body.StartsWith('0') ? (body.Length > 1 ? Convert.ToInt64(body, 8) : 0) : long.Parse(body, s_inv);
        }
        catch (OverflowException) { return (long.MaxValue, false); }
        return (t.StartsWith('-') ? -v : v, m.Length == t.Length);
    }

    private static (double Value, bool Valid) CFloat(string s)
    {
        var t = s.Trim();
        var m = System.Text.RegularExpressions.Regex.Match(t, @"^[+-]?(\d+\.?\d*([eE][+-]?\d+)?|\.\d+([eE][+-]?\d+)?|inf|nan)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            return (0, t.Length == 0);
        }

        var text = m.Value.ToLowerInvariant();
        double v = text.EndsWith("inf") ? (text.StartsWith('-') ? double.NegativeInfinity : double.PositiveInfinity)
            : text.EndsWith("nan") ? double.NaN : double.Parse(m.Value, s_inv);
        return (v, m.Length == t.Length);
    }

    /// <summary>
    /// Implements printf's <c>%q</c>: quotes a string so that bash would read it back as one word.
    /// </summary>
    internal static string ShellQuote(string s)
    {
        if (s.Length == 0)
        {
            return "''";
        }

        if (s_shellSafe.IsMatch(s))
        {
            return s;
        }

        var sb = new StringBuilder();
        if (s.Any(c => c < 32 || c == 127))
        {
            sb.Append("$'");
            foreach (var c in s)
            {
                sb.Append(c switch
                {
                    '\\' => "\\\\",
                    '\'' => "\\'",
                    '\n' => "\\n",
                    '\t' => "\\t",
                    '\r' => "\\r",
                    '\u001b' => "\\E",
                    _ when c < 32 || c == 127 => "\\" + Convert.ToString(c, 8).PadLeft(3, '0'),
                    _ => c.ToString(),
                });
            }

            return sb.Append('\'').ToString();
        }
        foreach (var c in s)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c > 127 || "_./+:,=@%^-".Contains(c)))
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Formats one number as C's printf does, with the flags <c>-0 +#</c>, a width, a precision and the conversions
    /// <c>d o x X e E f g G</c>.
    /// </summary>
    internal static string FormatNumber(string flags, int width, int? prec, char conv, double fval, long ival)
    {
        bool left = flags.Contains('-'), zero = flags.Contains('0') && !left, alt = flags.Contains('#');
        bool negative;
        string body;
        if (conv is 'd' or 'o' or 'x' or 'X')
        {
            negative = ival < 0;
            ulong mag = negative ? (ulong)(-(ival + 1)) + 1 : (ulong)ival;
            body = conv switch
            {
                'o' => Convert.ToString((long)mag, 8),
                'x' => mag.ToString("x"),
                'X' => mag.ToString("X"),
                _ => mag.ToString(s_inv),
            };
            if (prec is { } p) { body = p == 0 && mag == 0 ? "" : body.PadLeft(p, '0'); zero = false; }
            if (alt && conv == 'o' && !body.StartsWith('0'))
            {
                body = "0" + body;
            }

            if (alt && conv is 'x' or 'X' && mag != 0)
            {
                body = (conv == 'x' ? "0x" : "0X") + body;
            }
        }
        else
        {
            negative = fval < 0 || (fval == 0 && double.IsNegative(fval));
            double mag = Math.Abs(fval);
            int pr = prec ?? 6;
            if (double.IsNaN(fval))
            {
                body = char.IsUpper(conv) ? "NAN" : "nan";
            }
            else if (double.IsInfinity(fval))
            {
                body = char.IsUpper(conv) ? "INF" : "inf";
            }
            else
            {
                body = char.ToLowerInvariant(conv) switch
                {
                    'f' => mag.ToString("F" + pr, s_inv),
                    'e' => Exponent(mag, pr, conv == 'E'),
                    _ => General(mag, pr, conv == 'G', alt),
                };
            }

            if (double.IsNaN(fval) || double.IsInfinity(fval))
            {
                zero = false;
            }
        }
        var sign = negative ? "-" : flags.Contains('+') ? "+" : flags.Contains(' ') ? " " : "";
        int pad = width - sign.Length - body.Length;
        if (pad <= 0)
        {
            return sign + body;
        }

        if (left)
        {
            return sign + body + new string(' ', pad);
        }

        if (zero)
        {
            var prefix = body.StartsWith("0x") || body.StartsWith("0X") ? body[..2] : "";
            return sign + prefix + new string('0', pad) + body[prefix.Length..];
        }
        return new string(' ', pad) + sign + body;
    }

    private static string Exponent(double mag, int prec, bool upper)
    {
        var s = mag.ToString((upper ? "E" : "e") + prec, s_inv); // For example, 1.234500e+003.
        int e = s.IndexOfAny(['e', 'E']);
        var exp = s[(e + 2)..].TrimStart('0');
        return s[..(e + 2)] + exp.PadLeft(2, '0');
    }

    private static string General(double mag, int prec, bool upper, bool alt)
    {
        int p = prec == 0 ? 1 : prec;
        if (mag == 0)
        {
            return alt ? "0." + new string('0', p - 1) : "0";
        }

        var e = Exponent(mag, p - 1, upper);
        int x = int.Parse(e[(e.IndexOfAny(['e', 'E']) + 1)..], s_inv);
        string body = p > x && x >= -4 ? mag.ToString("F" + (p - 1 - x), s_inv) : e;
        if (alt)
        {
            return body;
        }

        int ePos = body.IndexOfAny(['e', 'E']);
        string mant = ePos < 0 ? body : body[..ePos], rest = ePos < 0 ? "" : body[ePos..];
        if (mant.Contains('.'))
        {
            mant = mant.TrimEnd('0').TrimEnd('.');
        }

        return mant + rest;
    }

    private const char StopMark = '\uE001';

    /// <summary>
    /// Formats as bash's printf does: C conversions, with the format reused while arguments remain.
    /// </summary>
    /// <param name="format">The format string.</param>
    /// <param name="args">The arguments the conversions consume.</param>
    /// <param name="errors">A list that collects the errors for bad numbers, or <see langword="null"/>.</param>
    /// <param name="now">The time <c>%(fmt)T</c> uses for "now", or <see langword="null"/> for the current UTC time.</param>
    /// <returns>The formatted text.</returns>
    public static string Format(string format, List<string> args, List<string>? errors = null, DateTime? now = null)
    {
        var fmt = Builtins.Unescape(format, keepUnknown: true);
        var sb = new StringBuilder();
        int next = 0;
        bool stop = false; // A \c in a %b argument ends all output, including the rest of the format.
        string Take() { var v = next < args.Count ? args[next] : ""; next++; return v; }
        do
        {
            int before = next;
            sb.Append(s_spec.Replace(fmt, m =>
            {
                char conv = m.Groups[5].Value[0];
                if (conv == '%')
                {
                    return "%";
                }

                if (conv == 'u')
                {
                    conv = 'd';
                }

                if (m.Groups[4].Success != (conv == 'T'))
                {
                    return m.Value;
                }

                var flags = m.Groups[1].Value;
                int width = 0;
                if (m.Groups[2].Value == "*")
                {
                    var w = CInteger(Take()).Value;
                    if (w < 0) { flags += "-"; w = -w; }
                    width = (int)Math.Min(w, 10_000);
                }
                else if (m.Groups[2].Value.Length > 0)
                {
                    width = (int)Math.Min(long.Parse(m.Groups[2].Value, s_inv), 10_000);
                }

                int? prec = null;
                if (m.Groups[3].Success)
                {
                    prec = m.Groups[3].Value == "*" ? (int)Math.Clamp(CInteger(Take()).Value, 0, 10_000)
                        : m.Groups[3].Value.Length > 0 ? (int)Math.Min(long.Parse(m.Groups[3].Value, s_inv), 10_000) : 0;
                }

                var arg = Take();
                if (conv is 's' or 'b' or 'q' or 'c' or 'T')
                {
                    if (stop)
                    {
                        return "";
                    }

                    if (conv == 'b' && arg.IndexOf("\\c", StringComparison.Ordinal) is var cut and >= 0) { arg = arg[..cut]; stop = true; return Builtins.Unescape(arg, keepUnknown: true, echo: true) + StopMark; }
                    var text = conv switch
                    {
                        'b' => Builtins.Unescape(arg, keepUnknown: true, echo: true),
                        'q' => ShellQuote(arg),
                        'c' => arg.Length > 0 ? arg[..1] : "",
                        // %(fmt)T formats a time in seconds since the epoch; -1 or nothing means now (in UTC, like the
                        // rest of this machine).
                        'T' => Builtins.Strftime(arg is "" or "-1" or "-2" ? now ?? DateTime.UtcNow : DateTime.UnixEpoch.AddSeconds(CInteger(arg).Value), m.Groups[4].Value),
                        _ => arg,
                    };
                    if (prec is { } p && p < text.Length && conv != 'c')
                    {
                        text = text[..p];
                    }

                    return flags.Contains('-') ? text.PadRight(width) : text.PadLeft(width);
                }
                if (conv is 'd' or 'i' or 'o' or 'x' or 'X')
                {
                    var (v, ok) = CInteger(arg);
                    if (!ok)
                    {
                        errors?.Add($"printf: {arg}: invalid number");
                    }

                    return FormatNumber(flags, width, prec, conv == 'i' ? 'd' : conv, 0, v);
                }
                var (f, fok) = CFloat(arg);
                if (!fok)
                {
                    errors?.Add($"printf: {arg}: invalid number");
                }

                return FormatNumber(flags, width, prec, conv, f, 0);
            }));
            if (stop) { sb.Length = sb.ToString().IndexOf(StopMark); break; }
            if (next == before)
            {
                break; // The format consumed no arguments.
            }
        } while (next < args.Count);
        return sb.ToString();
    }
}

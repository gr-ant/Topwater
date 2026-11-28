// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Text;

namespace Topwater;

/// <summary>
/// Carries arbitrary bytes through the shell's string pipes and redirections without loss, in the manner of Python's
/// "surrogateescape" error handler.
/// </summary>
/// <remarks>
/// Valid UTF-8 decodes as usual, and each byte that is not valid UTF-8 becomes a lone surrogate in the range
/// U+DC80..U+DCFF. Text is unaffected, binary output (<c>gzip -c</c>, <c>tar cf -</c>) survives <c>|</c> and
/// <c>&gt;</c>, and files store the original bytes.
/// </remarks>
internal static class ByteText
{
    private const char First = '\uDC80', Last = '\uDCFF';

    public static string Decode(byte[] data)
    {
        if (System.Text.Unicode.Utf8.IsValid(data))
        {
            return Encoding.UTF8.GetString(data);
        }

        var sb = new StringBuilder(data.Length);
        var rest = data.AsSpan();
        while (rest.Length > 0)
        {
            if (Rune.DecodeFromUtf8(rest, out var rune, out int used) == System.Buffers.OperationStatus.Done)
            {
                sb.Append(rune.ToString());
            }
            else { sb.Append((char)(First + rest[0] - 0x80)); used = 1; } // Only bytes of 0x80 and above can be invalid.
            rest = rest[used..];
        }
        return sb.ToString();
    }

    public static bool HasEscapes(string? text) => text != null && text.AsSpan().IndexOfAnyInRange(First, Last) >= 0;

    /// <summary>
    /// Gets the bytes that <paramref name="text"/> stands for: its UTF-8 encoding, with escaped bytes restored.
    /// </summary>
    /// <param name="text">The text to encode.</param>
    /// <returns>The encoded bytes.</returns>
    public static byte[] Encode(string text)
    {
        if (!HasEscapes(text))
        {
            return Encoding.UTF8.GetBytes(text);
        }

        var bytes = new List<byte>(text.Length);
        Span<byte> buf = stackalloc byte[4];
        var rest = text.AsSpan();
        while (rest.Length > 0)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out int used) == System.Buffers.OperationStatus.Done)
            {
                foreach (var b in buf[..rune.EncodeToUtf8(buf)])
                {
                    bytes.Add(b);
                }
            }
            else if (rest[0] is >= First and <= Last)
            {
                bytes.Add((byte)(rest[0] - First + 0x80));
            }
            else
            {
                bytes.AddRange([0xEF, 0xBF, 0xBD]); // Any other lone surrogate becomes U+FFFD, as a UTF-8 encoder would write it.
            }

            rest = rest[used..];
        }
        return [.. bytes];
    }

    /// <summary>
    /// Turns escaped bytes that together spell valid UTF-8 into those characters (<c>printf '\xc3\xa9'</c> is é); the
    /// rest stay escaped.
    /// </summary>
    /// <param name="text">The text to rejoin.</param>
    /// <returns>The text with valid UTF-8 sequences decoded.</returns>
    public static string Rejoin(string text) => HasEscapes(text) ? Decode(Encode(text)) : text;

    /// <summary>
    /// Prepares text that leaves the shell: escaped bytes show as U+FFFD, as a lossy UTF-8 decode would show them.
    /// </summary>
    /// <param name="text">The text to convert.</param>
    /// <returns>The text with every escaped byte replaced by U+FFFD.</returns>
    public static string Printable(string text) => HasEscapes(text) ? Encoding.UTF8.GetString(Encode(text)) : text;
}

/// <summary>
/// Reads and writes strings in .topwater JSON the way the Python and TypeScript ports write them: an escaped byte (a lone
/// surrogate) is the JSON escape <c>\udcXX</c>, which System.Text.Json would otherwise write as U+FFFD and refuse to read.
/// </summary>
/// <remarks>
/// shortcut: object keys still go through the default writer and come out as U+FFFD, which is acceptable while only
/// array keys can hold such a byte; handle keys here too if that changes.
/// </remarks>
internal sealed class EscapedStringConverter : System.Text.Json.Serialization.JsonConverter<string>
{
    public override string Read(ref System.Text.Json.Utf8JsonReader r, Type type, System.Text.Json.JsonSerializerOptions o) => ReadString(ref r);
    public override string ReadAsPropertyName(ref System.Text.Json.Utf8JsonReader r, Type type, System.Text.Json.JsonSerializerOptions o) => ReadString(ref r);
    public override void WriteAsPropertyName(System.Text.Json.Utf8JsonWriter w, string value, System.Text.Json.JsonSerializerOptions o) => w.WritePropertyName(value);

    public override void Write(System.Text.Json.Utf8JsonWriter w, string value, System.Text.Json.JsonSerializerOptions o)
    {
        if (value.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') < 0) { w.WriteStringValue(value); return; }
        var sb = new StringBuilder(value.Length + 8).Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                sb.Append(c).Append(value[++i]);
            }
            else if (char.IsSurrogate(c) || c < 0x20 || c == 0x7f)
            {
                sb.Append($"\\u{(int)c:x4}");
            }
            else if (c is '"' or '\\')
            {
                sb.Append('\\').Append(c);
            }
            else
            {
                sb.Append(c);
            }
        }
        w.WriteRawValue(sb.Append('"').ToString(), skipInputValidation: true);
    }

    private static string ReadString(ref System.Text.Json.Utf8JsonReader r)
    {
        if (r.TokenType is not (System.Text.Json.JsonTokenType.String or System.Text.Json.JsonTokenType.PropertyName))
        {
            throw new System.Text.Json.JsonException();
        }

        try { return r.GetString()!; }
        catch (InvalidOperationException)
        {
            // The string holds a lone surrogate escape. The reader has already checked the syntax, so undo the escapes by hand.
            ReadOnlySpan<byte> raw = r.HasValueSequence ? System.Buffers.BuffersExtensions.ToArray(r.ValueSequence) : r.ValueSpan;
            var sb = new StringBuilder(raw.Length);
            int i = 0;
            while (i < raw.Length)
            {
                int j = raw[i..].IndexOf((byte)'\\');
                if (j < 0)
                {
                    j = raw.Length - i;
                }

                sb.Append(Encoding.UTF8.GetString(raw.Slice(i, j)));
                if ((i += j) >= raw.Length)
                {
                    break;
                }

                char e = (char)raw[i + 1];
                if (e == 'u') { sb.Append((char)Convert.ToInt32(Encoding.ASCII.GetString(raw.Slice(i + 2, 4)), 16)); i += 6; }
                else { sb.Append(e switch { 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => e }); i += 2; }
            }
            return sb.ToString();
        }
    }
}

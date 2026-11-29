// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Describes the web access that a shell's <c>curl</c> and <c>wget</c> get through <see cref="Shell.AllowWeb(WebPolicy)"/>.
/// </summary>
/// <remarks>
/// Without a policy the machine has no network, and every host fails to resolve. See docs/web.md.
/// </remarks>
public sealed class WebPolicy
{
    /// <summary>
    /// Gets the host names the agent may reach.
    /// </summary>
    /// <remarks>
    /// An entry is an exact name such as <c>api.github.com</c>, or <c>*.wikipedia.org</c> for that name's subdomains (but not the
    /// name itself). Hosts are reached on the scheme's default port (443, or 80 for http); <c>name:8443</c> allows that port
    /// instead.
    /// </remarks>
    public IReadOnlyList<string> Domains { get; init; } = [];
    /// <summary>
    /// Gets the HTTP methods the agent may use. GET also allows HEAD.
    /// </summary>
    public IReadOnlyList<string> Methods { get; init; } = ["GET"];
    /// <summary>
    /// Gets the HTTP methods the agent may use only after <see cref="ShellOptions.EffectApprover"/> approves each request.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A method listed here is allowed even when <see cref="Methods"/> leaves it out; GET here also covers HEAD. The request waits
    /// at the moment it would be sent, after every other check, and goes out only on a yes. Each redirect is a new request, so a
    /// redirect to another URL asks again. One yes covers <c>curl --retry</c> of the same request within one command, and a no
    /// refuses the same request for the rest of the call. See docs/web.md.
    /// </para>
    /// <para>
    /// The list is empty by default. A shell refuses a policy with a list but no approver.
    /// </para>
    /// </remarks>
    [Experimental("TW005")]
    public IReadOnlyList<string> ApprovalMethods { get; init; } = [];
    /// <summary>
    /// Gets a value indicating whether plain <c>http://</c> is permitted as well as <c>https://</c>.
    /// </summary>
    public bool AllowHttp { get; init; }
    /// <summary>
    /// Gets the most bytes of a response body. The body is read as it streams in, never whole; past this size it is
    /// cut and the command fails.
    /// </summary>
    public long MaxResponseBytes { get; init; } = 10_000_000;
    /// <summary>
    /// Gets the most requests in one tool call. Each redirect counts as a request.
    /// </summary>
    public int MaxRequestsPerCall { get; init; } = 20;
    /// <summary>
    /// Gets the most requests over the shell's lifetime.
    /// </summary>
    public int MaxRequests { get; init; } = 500;
    /// <summary>
    /// Gets the time limit for each request. The call's own limit (<see cref="ShellOptions.MaxCallDuration"/>) still
    /// applies.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>
    /// Gets the most redirects one command follows. Each one is checked against this policy, as the first URL is.
    /// </summary>
    public int MaxRedirects { get; init; } = 10;
    /// <summary>
    /// Gets the functions that supply the Authorization header for a host.
    /// </summary>
    /// <remarks>
    /// The key is an exact name in <see cref="Domains"/>, or <c>name:port</c> for a port other than the default. The function is
    /// called in host code for every request to that host. The agent never sees the header, cannot replace it, and it is
    /// scrubbed from what comes back.
    /// </remarks>
    public Dictionary<string, Func<string>> Credentials { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Gets a value indicating whether a refused host explains itself.
    /// </summary>
    /// <remarks>
    /// When <see langword="true"/> (the default), a refused host says "Blocked by the web policy: ... (allowed: ...)". When
    /// <see langword="false"/>, it fails like an unknown host or an unreachable address, as on a machine with no network.
    /// </remarks>
    public bool ExplainBlocked { get; init; } = true;
    /// <summary>
    /// Gets the handler that sends the requests instead of the network, for tests or proxies.
    /// </summary>
    /// <remarks>
    /// The handler must not follow redirects or keep cookies, and should not use a proxy you did not choose. The private-address
    /// check happens where the name is resolved, so a handler that connects somewhere itself must make that check.
    /// </remarks>
    public HttpMessageHandler? Handler { get; init; }
    /// <summary>
    /// Gets the label of what the web returns, when <see cref="ShellOptions.Labels"/> tracks labels. The default is
    /// <see cref="DataLabel.Untrusted"/>: a page can say anything.
    /// </summary>
    [Experimental("TW006")]
    public DataLabel Label { get; init; } = DataLabel.Untrusted;
    /// <summary>
    /// Gets the most a request may carry, when <see cref="ShellOptions.Labels"/> tracks labels. The default accepts public data
    /// of any integrity, so private data never leaves through <c>curl</c> or <c>wget</c>.
    /// </summary>
    /// <remarks>
    /// The check covers the whole request (URL, headers and body), since the running command's label covers all it read,
    /// and it runs before every request, a redirect's included. See docs/labels.md.
    /// </remarks>
    [Experimental("TW006")]
    public DataLabel Accepts { get; init; } = DataLabel.Untrusted;
}

/// <summary>
/// One request a recorded call made and what came back (or how it failed), stored so that a replay never touches the network.
/// </summary>
/// <param name="Method">The HTTP method of the request.</param>
/// <param name="Url">The URL the request went to.</param>
/// <param name="Status">The response status code, or 0 when no response came.</param>
/// <param name="Reason">The response's reason phrase.</param>
/// <param name="Headers">The response headers, in the order they came.</param>
/// <param name="Body">The response body.</param>
public sealed record WebExchange(string Method, string Url, int Status, string Reason, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body)
{
    /// <summary>
    /// Gets how the request failed, or <see langword="null"/> when it got an answer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The value is one of <c>resolve</c>, <c>blocked</c>, <c>connect</c>, <c>timeout</c>, <c>tls</c> or <c>recv</c>; <c>refused</c>
    /// (the approver said no, and <see cref="Reason"/> holds its reason; nothing was sent); <c>partial</c>
    /// (the body ended before its Content-Length or last chunk); <c>reset</c> (the connection was reset during the body);
    /// <c>weird</c> (an unreadable status line or header); or <c>empty</c> (the connection closed before any response).
    /// </para>
    /// <para>
    /// When there is also a status (<c>partial</c> or <c>reset</c>), the body ended early and holds what came.
    /// </para>
    /// </remarks>
    public string? Error { get; init; }
}

/// <summary>
/// Why a request failed. Each command turns it into its own message and exit status.
/// </summary>
internal enum WebError { BadUrl, BadHostname, Protocol, Resolve, Connect, Timeout, Tls, Recv, Partial, Reset, Weird, Empty, TooLarge, Redirects, Policy, Replay, BadHeader }

internal sealed class WebFailure(WebError kind, string host = "", int port = 0, string? blocked = null) : Exception(kind.ToString())
{
    public WebError Kind { get; } = kind;
    public string Host { get; } = host;
    public int Port { get; } = port;
    /// <summary>
    /// Set when the policy refused the request: what an explaining message says.
    /// </summary>
    public string? Blocked { get; init; } = blocked;
    public string Detail { get; init; } = "";
    /// <summary>
    /// What the host's own code threw. It is for <see cref="ShellOptions.OnHostError"/> only, since it may describe
    /// the secret.
    /// </summary>
    public Exception? HostError { get; init; }
}

/// <summary>
/// A URL as Topwater reads it, the same in every port: http or https, a host (IPv4 in any <c>inet_aton</c> form becomes
/// a canonical dotted quad), a port, and the path with its query. User info is kept for basic auth, never used as the host.
/// </summary>
internal sealed record WebUrl(string Scheme, string Host, int Port, string PathAndQuery, string? UserInfo, byte[]? Ip)
{
    public bool DefaultPort => this.Port == (this.Scheme == "https" ? 443 : 80);
    public string HostForUrl => this.Host.Contains(':') ? $"[{this.Host}]" : this.Host;
    public override string ToString() => $"{this.Scheme}://{this.HostForUrl}{(this.DefaultPort ? "" : ":" + this.Port)}{this.PathAndQuery}";

    /// <summary>
    /// Parses <paramref name="text"/>. A missing scheme means http, as in curl. Throws <see cref="WebFailure"/>.
    /// </summary>
    public static WebUrl Parse(string text)
    {
        int sep = text.IndexOf("://", StringComparison.Ordinal);
        string scheme = sep < 0 ? "http" : text[..sep].ToLowerInvariant(), rest = sep < 0 ? text : text[(sep + 3)..];
        if (sep >= 0 && (scheme.Length == 0 || !scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')))
        {
            throw new WebFailure(WebError.BadUrl);
        }

        if (scheme is not ("http" or "https"))
        {
            throw new WebFailure(WebError.Protocol, scheme);
        }

        if (rest.Any(c => c <= ' ' || c >= 127))
        {
            throw new WebFailure(WebError.BadUrl);
        }

        int end = rest.IndexOfAny(['/', '?', '#']);
        string authority = end < 0 ? rest : rest[..end], tail = end < 0 ? "" : rest[end..];
        int hash = tail.IndexOf('#');
        if (hash >= 0)
        {
            tail = tail[..hash];
        }

        if (!tail.StartsWith('/'))
        {
            tail = "/" + tail;
        }

        string? user = null;
        int at = authority.IndexOf('@'); // The first @, as curl reads it: "a@b@host" has the host "b@host", which is refused.
        if (at >= 0) { user = authority[..at]; authority = authority[(at + 1)..]; }
        string host, portText = "";
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close < 0)
            {
                throw new WebFailure(WebError.BadUrl);
            }

            host = authority[1..close].ToLowerInvariant();
            var after = authority[(close + 1)..];
            if (after.Length > 0) { if (!after.StartsWith(':')) { throw new WebFailure(WebError.BadUrl); } portText = after[1..]; }
            if (WebAddresses.ParseIPv6(host) is not { } v6)
            {
                throw new WebFailure(WebError.BadUrl);
            }

            return new(scheme, host, ParsePort(portText, scheme), tail, user, v6);
        }
        int colon = authority.IndexOf(':');
        host = (colon < 0 ? authority : authority[..colon]).ToLowerInvariant();
        if (colon >= 0)
        {
            portText = authority[(colon + 1)..];
        }

        if (host.EndsWith('.'))
        {
            host = host[..^1];
        }

        if (host.Length == 0 || host.Length > 253 || !host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_') || host.Contains(".."))
        {
            throw new WebFailure(WebError.BadHostname);
        }

        var v4 = WebAddresses.ParseIPv4(host);
        return new(scheme, v4 is null ? host : string.Join('.', v4), ParsePort(portText, scheme), tail, user, v4);
    }

    private static int ParsePort(string text, string scheme)
    {
        if (text.Length == 0)
        {
            return scheme == "https" ? 443 : 80;
        }

        if (text.Length > 5 || !text.All(char.IsAsciiDigit) || int.Parse(text) is var p && (p < 1 || p > 65535))
        {
            throw new WebFailure(WebError.BadUrl);
        }

        return p;
    }

    /// <summary>
    /// Resolves a redirect's Location against this URL. It may be absolute, scheme-relative, absolute-path or
    /// relative.
    /// </summary>
    public WebUrl Resolve(string location)
    {
        if (location.Contains("://"))
        {
            return Parse(location);
        }

        var origin = $"{this.Scheme}://{this.HostForUrl}{(this.DefaultPort ? "" : ":" + this.Port)}";
        if (location.StartsWith("//"))
        {
            return Parse(this.Scheme + ":" + location);
        }

        if (location.StartsWith('/'))
        {
            return Parse(origin + location);
        }

        var path = this.PathAndQuery.Split('?')[0];
        return Parse(origin + path[..(path.LastIndexOf('/') + 1)] + location);
    }
}

/// <summary>
/// Decides which addresses the agent may never reach, whatever the policy says.
/// </summary>
internal static class WebAddresses
{
    /// <summary>
    /// Parses IPv4 the way <c>inet_aton</c> reads it: 1 to 4 parts, each decimal, <c>0x</c> hex or <c>0</c> octal
    /// (as in 127.1, 2130706433 or 0x7f.0.0.1).
    /// </summary>
    public static byte[]? ParseIPv4(string s)
    {
        var parts = s.Split('.');
        if (parts.Length > 4)
        {
            return null;
        }

        var nums = new ulong[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            int radix = 10;
            if (p.StartsWith("0x") || p.StartsWith("0X")) { radix = 16; p = p[2..]; if (p.Length == 0) { nums[i] = 0; continue; } }
            else if (p.Length > 1 && p[0] == '0') { radix = 8; p = p[1..]; }
            if (p.Length == 0 || p.Length > 12)
            {
                return null;
            }

            ulong v = 0;
            foreach (var c in p)
            {
                int d = char.IsAsciiDigit(c) ? c - '0' : char.IsAsciiHexDigitLower(c) ? c - 'a' + 10 : char.IsAsciiHexDigitUpper(c) ? c - 'A' + 10 : 99;
                if (d >= radix)
                {
                    return null;
                }

                v = v * (ulong)radix + (ulong)d;
            }
            nums[i] = v;
        }
        ulong last = nums[^1];
        for (int i = 0; i < nums.Length - 1; i++)
        {
            if (nums[i] > 255)
            {
                return null;
            }
        }

        if (last >= 1UL << (8 * (5 - nums.Length)))
        {
            return null;
        }

        ulong value = last;
        for (int i = 0; i < nums.Length - 1; i++)
        {
            value |= nums[i] << (8 * (3 - i));
        }

        return [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
    }

    public static byte[]? ParseIPv6(string s) =>
        s.Contains(':') && !s.Contains('%') && IPAddress.TryParse(s, out var a) && a.AddressFamily == AddressFamily.InterNetworkV6 ? a.GetAddressBytes() : null;

    /// <summary>
    /// Returns whether an address is blocked: loopback, private, link-local (including 169.254.169.254, the cloud
    /// metadata service), CGNAT, multicast, reserved, unspecified, documentation and benchmarking ranges. For IPv6 it also
    /// blocks ULA, site-local and Teredo addresses, and checks any IPv4 address it embeds.
    /// </summary>
    public static bool IsBlocked(byte[] a)
    {
        if (a.Length == 4)
        {
            byte x = a[0], y = a[1];
            return x is 0 or 10 or 127 || x >= 224 || x == 100 && (y & 0xC0) == 64 || x == 169 && y == 254 || x == 172 && (y & 0xF0) == 16
                || x == 192 && y == 168 || x == 192 && y == 0 && a[2] is 0 or 2 || x == 198 && (y & 0xFE) == 18 || x == 198 && y == 51 && a[2] == 100
                || x == 203 && y == 0 && a[2] == 113 || x == 192 && y == 88 && a[2] == 99 || x == 168 && y == 63 && a[2] == 129 && a[3] == 16; // The 6to4 relay and the Azure host address.
        }
        if (a.Length != 16)
        {
            return true;
        }

        bool Zero(int from, int to) { for (int i = from; i < to; i++) { if (a[i] != 0) { return false; } } return true; }
        if (Zero(0, 10) && a[10] == 0xff && a[11] == 0xff)
        {
            return IsBlocked(a[12..]);               // ::ffff:a.b.c.d (IPv4-mapped).
        }

        if (Zero(0, 12))
        {
            return true;                                                               // ::, ::1 and ::a.b.c.d.
        }

        if (Zero(0, 8) && a[8] == 0xff && a[9] == 0xff && a[10] == 0 && a[11] == 0)
        {
            return true;    // ::ffff:0:a.b.c.d, IPv4-translated.
        }

        if (a[0] == 0x01 && Zero(1, 8))
        {
            return true;                                                // 100::/64, discard.
        }

        if (a[0] == 0x20 && a[1] == 0x01 && a[2] == 0 && (a[3] & 0xF0) == 0x20)
        {
            return true;        // 2001:20::/28, ORCHIDv2.
        }

        if (a[0] == 0x3f && a[1] == 0xff && (a[2] & 0xF0) == 0)
        {
            return true;                        // 3fff::/20, documentation.
        }

        if (a[0] == 0x5f && a[1] == 0x00)
        {
            return true;                                              // 5f00::/16, SRv6.
        }

        if (a[0] == 0 && a[1] == 0x64 && a[2] == 0xff && a[3] == 0x9b)
        {
            return IsBlocked(a[12..]);   // 64:ff9b::/96, NAT64.
        }

        if (a[0] == 0x20 && a[1] == 0x02)
        {
            return IsBlocked(a[2..6]);                                // 2002::/16, 6to4.
        }

        if (a[0] == 0x20 && a[1] == 0x01 && (a[2] == 0 && a[3] == 0 || a[2] == 0x0d && a[3] == 0xb8))
        {
            return true; // Teredo and documentation.
        }

        return (a[0] & 0xFE) == 0xFC || a[0] == 0xFE && (a[1] & 0xC0) is 0x80 or 0xC0 || a[0] == 0xFF; // ULA, link-local, site-local and multicast.
    }
}

internal sealed record WebResponse(WebUrl Url, string Method, int Status, string Reason, List<KeyValuePair<string, string>> Headers, byte[] Body, bool Truncated)
{
    /// <summary>
    /// <c>partial</c> or <c>reset</c> when the body ended early; the body is then what came.
    /// </summary>
    public string? Error { get; init; }

    public string? Header(string name) => this.Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>
/// One shell's web access: the policy, its counters and the exchanges of the current call (for recordings), or the
/// recorded exchanges that a replay serves instead of the network.
/// </summary>
internal sealed class WebSession
{
    public const int MaxHeaderBytes = 64 * 1024;
    public const int MaxRequestBytes = 1_000_000; // shortcut: A fixed upload cap, like RegisterApi's. Make it a policy option when a host needs more.
    private static readonly HashSet<string> s_droppedHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Host", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive", "Upgrade", "TE", "Trailer", "Proxy-Authorization", "Proxy-Connection" };

    private static readonly SocketsHttpHandler s_defaultHandler = PinnedHandler();

    /// <summary>
    /// Creates the network handler: no redirects, cookies, proxy or decompression, and every connection pinned to a checked
    /// address.
    /// </summary>
    /// <remarks>
    /// Tests pass their own handler (through <see cref="WebPolicy.Handler"/>) made with <paramref name="resolve"/> in place of DNS
    /// and with <paramref name="allowLoopback"/>, which SKIPS the check for loopback addresses and must never be used for an
    /// agent's shell. The choice is per handler, so nothing switches the check off for any other shell.
    /// </remarks>
    internal static SocketsHttpHandler PinnedHandler(Func<string, IPAddress[]>? resolve = null, bool allowLoopback = false) => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.None,
        MaxResponseHeadersLength = MaxHeaderBytes / 1024, PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectCallback = (context, ct) => ConnectPinnedAsync(context, resolve, allowLoopback, ct),
        ResponseHeaderEncodingSelector = (_, _) => NulMarkedLatin1.Instance,
    };

    /// <summary>
    /// Latin-1 with NUL read as U+2400. .NET 10 turns a NUL in a response header into a space, but curl refuses such a
    /// response; U+2400 cannot come from Latin-1, so the mark is unambiguous.
    /// </summary>
    private sealed class NulMarkedLatin1 : Encoding
    {
        public static readonly NulMarkedLatin1 Instance = new();
        public override int GetByteCount(char[] chars, int index, int count) => count;
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
        {
            for (int i = 0; i < charCount; i++)
            {
                bytes[byteIndex + i] = chars[charIndex + i] == '\u2400' ? (byte)0 : (byte)chars[charIndex + i];
            }

            return charCount;
        }
        public override int GetCharCount(byte[] bytes, int index, int count) => count;
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            for (int i = 0; i < byteCount; i++)
            {
                chars[charIndex + i] = bytes[byteIndex + i] == 0 ? '\u2400' : (char)bytes[byteIndex + i];
            }

            return byteCount;
        }
        public override int GetMaxByteCount(int charCount) => charCount;
        public override int GetMaxCharCount(int byteCount) => byteCount;
    }
    private static readonly HttpClient s_defaultClient = new(s_defaultHandler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    /// <summary>
    /// The policy of a shell with no web access: no host is allowed, and each fails like a name that does not resolve.
    /// </summary>
    internal static readonly WebPolicy NoNetwork = new() { ExplainBlocked = false };

    private readonly HttpClient _client;
    private readonly List<(bool Wild, string Name, int? Port)> _domains = [];
    private readonly HashSet<string> _methods = new(StringComparer.Ordinal);
    private readonly HashSet<string> _approvalMethods = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<string>> _credentials = new(StringComparer.Ordinal);
    private readonly List<WebExchange> _log = [];
    private readonly IReadOnlyList<WebExchange>? _replay;
    private int _replayAt, _total, _thisCall;

    public WebPolicy Policy { get; }
    /// <summary>
    /// Gets or sets the shell's approvals, which requests under <see cref="WebPolicy.ApprovalMethods"/> ask. Without them such a
    /// request is refused.
    /// </summary>
    public EffectGate? Effects { get; set; }
    /// <summary>
    /// Gets or sets the shell's labels, which each request is checked against (<see cref="WebPolicy.Accepts"/>).
    /// </summary>
    public LabelFlow? Labels { get; set; }
    /// <summary>
    /// Gets a value indicating whether the session serves a recording's responses instead of the network.
    /// </summary>
    public bool IsReplay => this._replay != null;

    public WebSession(WebPolicy policy, IReadOnlyList<WebExchange>? replay = null)
    {
        this.Policy = policy;
        foreach (var d in policy.Domains)
        {
            if (d is null)
            {
                throw new ArgumentException("Domains holds a null", nameof(policy));
            }

            var (name, port) = HostPort(d) ?? throw new ArgumentException($"{d}: a domain is a host name or *.name for its subdomains, with an optional :port", nameof(policy));
            bool wild = name.StartsWith("*.");
            var bare = wild ? name[2..] : name;
            if (bare.Length == 0 || !bare.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_') || bare.Contains('*'))
            {
                throw new ArgumentException($"{d}: a domain is a host name or *.name for its subdomains, with an optional :port", nameof(policy));
            }

            this._domains.Add((wild, wild ? "." + bare : bare, port));
        }
        foreach (var (list, set, name) in new[] { (policy.Methods, this._methods, "Methods"), (policy.ApprovalMethods, this._approvalMethods, "ApprovalMethods") })
        {
            foreach (var m in list)
            {
                if (m is null)
                {
                    throw new ArgumentException($"{name} holds a null", nameof(policy));
                }

                if (m.Length == 0 || !m.All(char.IsAsciiLetter))
                {
                    throw new ArgumentException($"{m}: not an HTTP method", nameof(policy));
                }

                set.Add(m.ToUpperInvariant());
            }

            if (set.Contains("GET"))
            {
                set.Add("HEAD");
            }
        }


        foreach (var (key, auth) in policy.Credentials)
        {
            if (HostPort(key) is not var (h, port) || !this._domains.Any(d => !d.Wild && d.Name == h))
            {
                throw new ArgumentException($"{key}: credentials need an exact host name from Domains, with an optional :port", nameof(policy));
            }

            this._credentials[port is { } p ? $"{h}:{p}" : h] = auth;
        }
        if (policy.MaxRedirects < 0 || policy.MaxRequests < 0 || policy.MaxRequestsPerCall < 0 || policy.MaxResponseBytes < 0)
        {
            throw new ArgumentException("limits cannot be negative", nameof(policy));
        }

        for (var h = policy.Handler; h != null; h = (h as DelegatingHandler)?.InnerHandler)
        {
            if (h is HttpClientHandler { AllowAutoRedirect: true } or SocketsHttpHandler { AllowAutoRedirect: true })
            {
                throw new ArgumentException("the handler follows redirects, which would skip the policy check of each hop; set AllowAutoRedirect = false", nameof(policy));
            }

            if (h is HttpClientHandler { UseCookies: true } or SocketsHttpHandler { UseCookies: true })
            {
                throw new ArgumentException("the handler keeps cookies, which every shell using it would share; set UseCookies = false", nameof(policy));
            }
        }
        this._client = policy.Handler is { } handler ? new HttpClient(handler, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan } : s_defaultClient;
        this._replay = replay;
    }

    /// <summary>
    /// Starts a new tool call: its request count starts again, and its exchanges are collected afresh.
    /// </summary>
    public void BeginCall() { lock (this._log) { this._thisCall = 0; this._log.Clear(); } }
    /// <summary>
    /// Saves the running call's request count and exchanges, for a call run inside it (a host callback re-entering the
    /// shell), which <see cref="RestoreCall"/> puts back afterwards.
    /// </summary>
    public (int Count, List<WebExchange> Log) SaveCall() { lock (this._log) { return (this._thisCall, this._log.ToList()); } }
    public void RestoreCall((int Count, List<WebExchange> Log) saved) { lock (this._log) { this._thisCall = saved.Count; this._log.Clear(); this._log.AddRange(saved.Log); } }
    public List<WebExchange> TakeLog() { lock (this._log) { var l = this._log.ToList(); this._log.Clear(); return l; } }

    /// <summary>
    /// Parses "name" or "name:port", lower-cased and without a final dot. Returns <see langword="null"/> when the port
    /// is not a number from 1 to 65535.
    /// </summary>
    private static (string Name, int? Port)? HostPort(string text)
    {
        var t = text.Trim().ToLowerInvariant();
        int colon = t.LastIndexOf(':');
        int? port = null;
        if (colon >= 0)
        {
            if (!int.TryParse(t[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535)
            {
                return null;
            }

            port = p;
            t = t[..colon];
        }
        return (t.TrimEnd('.'), port);
    }

    private bool NameListed(string host) => this._domains.Any(d => d.Wild ? host.EndsWith(d.Name, StringComparison.Ordinal) : host == d.Name);
    private bool Allowed(WebUrl url) => this._domains.Any(d => (d.Wild ? url.Ip == null && url.Host.EndsWith(d.Name, StringComparison.Ordinal) : url.Host == d.Name)
        && (d.Port is { } p ? p == url.Port : url.DefaultPort));

    /// <summary>
    /// Gets the credential for this URL's host and port: the one for "host:port", or for "host" on the scheme's
    /// default port.
    /// </summary>
    public Func<string>? CredentialFor(WebUrl url) =>
        this._credentials.TryGetValue($"{url.Host}:{url.Port}", out var a) ? a : url.DefaultPort && this._credentials.TryGetValue(url.Host, out a) ? a : null;

    private static string Reason(string key, params (string, string)[] values) => CommandSpec.Message("curl", key, values);
    private string NotAllowed(WebUrl url)
    {
        var names = this.Policy.Domains.Select(d => d.Trim()).ToList();
        var allowed = names.Count == 0 ? "none" : string.Join(", ", names.Take(10)) + (names.Count > 10 ? $", and {names.Count - 10} more" : "");
        return Reason("reasonHost", ("host", url.HostForUrl + (url.DefaultPort ? "" : ":" + url.Port)), ("allowed", allowed));
    }

    private string Explain(string why) => this.Policy.ExplainBlocked ? why : null!;

    /// <summary>
    /// Checks whether the policy lets <paramref name="method"/> go to this URL's host, port and scheme. Nothing is sent
    /// and nothing is counted. Throws <see cref="WebFailure"/> when it is refused.
    /// </summary>
    public void Check(WebUrl url, string method)
    {
        if (url.Ip is { } ip && WebAddresses.IsBlocked(ip))
        {
            throw new WebFailure(WebError.Connect, url.Host, url.Port, this.Explain(Reason("reasonPrivate", ("host", url.Host))));
        }

        if (url.Ip == null && !this.NameListed(url.Host))
        {
            throw new WebFailure(WebError.Resolve, url.Host, url.Port, this.Explain(this.NotAllowed(url)));
        }

        if (!this.Allowed(url))
        {
            throw new WebFailure(WebError.Connect, url.Host, url.Port, this.Explain(this.NotAllowed(url))); // An IP address, or a port that is not listed.
        }

        if (url.Scheme == "http" && !this.Policy.AllowHttp)
        {
            throw new WebFailure(WebError.Protocol, "http") { Blocked = this.Policy.ExplainBlocked ? Reason("reasonHttps") : null };
        }

        if (!this._methods.Contains(method) && !this._approvalMethods.Contains(method))
        {
            throw new WebFailure(WebError.Policy, blocked: Reason("reasonMethod", ("method", method)));
        }
    }

    private static WebFailure Refusal(string method, WebUrl url, string? reason) =>
        new(WebError.Policy, blocked: Reason("reasonRefused", ("request", $"{method} {url}"), ("why", EffectGate.Why(reason))));

    /// <summary>
    /// Checks the URL against the policy, then sends one request without following redirects. The policy's credential
    /// for the host is added unless <paramref name="withCredential"/> is <see langword="false"/>. Throws
    /// <see cref="WebFailure"/>.
    /// </summary>
    /// <remarks>
    /// A method under <see cref="WebPolicy.ApprovalMethods"/> waits here for <see cref="Effects"/>, after every check and before the
    /// credential is fetched. <paramref name="scope"/> names the command that asks and holds what it already had approved.
    /// </remarks>
    public async Task<WebResponse> SendAsync(WebUrl url, string method, List<KeyValuePair<string, string>> headers, byte[]? body, TimeSpan timeout, CancellationToken ct, bool withCredential = true,
        EffectScope? scope = null, bool reuseApproval = true)
    {
        this.Check(url, method);
        if (body is { Length: > MaxRequestBytes })
        {
            throw new WebFailure(WebError.Policy, blocked: Reason("reasonBody", ("limit", MaxRequestBytes.ToString(CultureInfo.InvariantCulture))));
        }

        if (headers.Any(h => h.Key.Length == 0 || !h.Key.All(c => c > ' ' && c < 127 && c != ':') || h.Value.Any(c => c is '\r' or '\n' or '\0'))
            || headers.Sum(h => h.Key.Length + h.Value.Length + 4) > 16 * 1024)
        {
            throw new WebFailure(WebError.BadHeader);
        }

        string? labelReason = null;
        if (this.Labels is { Active: true } labels)
        {
            bool ask = labels.Options.OnViolation == LabelViolationAction.Ask;
            var sink = url.HostForUrl;
            if (labels.Check(labels.Current, this.Policy.Accepts, sink, (source, label, accepts) =>
                Reason("reasonLabel", ("source", source), ("label", label), ("sink", sink), ("accepts", accepts)), ask) is { } blocked)
            {
                if (!ask)
                {
                    labels.NoteBlocked($"{scope?.Program ?? "curl"}: {blocked}");
                    throw new WebFailure(WebError.Policy, blocked: blocked);
                }

                labelReason = blocked; // The approver decides, as for a method under ApprovalMethods.
            }
        }

        // The headers as they go out; the approver sees these, never the policy's credential, which is added after the yes.
        var sent = headers.Where(h => !s_droppedHeaders.Contains(h.Key) && !h.Key.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)).ToList();
        var auth = withCredential ? this.CredentialFor(url) : null;
        if (auth != null)
        {
            // The agent cannot replace the credential, nor ask for pieces of a page that shows it (two ranges that split it
            // would pass the scrub).
            sent.RemoveAll(h => h.Key is var k && (k.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || k.Equals("Range", StringComparison.OrdinalIgnoreCase)
                || k.Equals("If-Range", StringComparison.OrdinalIgnoreCase)));
        }

        EffectRequest? effect = null;
        string key = "";
        if (this._approvalMethods.Contains(method) || labelReason != null)
        {
            // The target is the URL as HttpClient sends it, with dot segments (also escaped ones) resolved.
            effect = EffectGate.Request(EffectKind.Web, scope?.Program ?? "web", method, new Uri(url.ToString()).AbsoluteUri, body, scope?.Context, sent) with { LabelReason = labelReason };
            key = EffectGate.Key(effect);
            if (this.Effects is { } gate && gate.WasRefused(key, out var earlier))
            {
                gate.NoteRepeat(effect, earlier); // Only the audit trail sees the attempt.
                throw Refusal(method, url, earlier); // Not asked, not counted and not recorded: the same answer as before.
            }
        }

        lock (this._log)
        {
            if (this._thisCall >= this.Policy.MaxRequestsPerCall)
            {
                throw new WebFailure(WebError.Policy, blocked: Reason("reasonCallLimit", ("limit", this.Policy.MaxRequestsPerCall.ToString(CultureInfo.InvariantCulture))));
            }

            if (this._total >= this.Policy.MaxRequests)
            {
                throw new WebFailure(WebError.Policy, blocked: Reason("reasonSessionLimit", ("limit", this.Policy.MaxRequests.ToString(CultureInfo.InvariantCulture))));
            }

            this._thisCall++; this._total++;
        }

        // A yes is reused only by --retry of the same request (the first hop of an attempt), never by a redirect hop.
        if (effect != null && !(reuseApproval && scope?.Approved.Contains(key) == true))
        {
            // A replay never asks: it gives the recorded refusal, or goes on to the recorded response of an approved request.
            var decision = this._replay != null ? this.RecordedRefusal(method, url.ToString()) is { } recorded ? new EffectDecision(false, recorded) : new EffectDecision(true)
                : this.Effects is { } gate ? await gate.AskAsync(effect, ct).ConfigureAwait(false) : new EffectDecision(false);
            if (!decision.Approved)
            {
                this.Effects?.Refuse(key, decision.Reason);
                if (this._replay == null)
                {
                    lock (this._log)
                    {
                        this._log.Add(new(method, url.ToString(), 0, decision.Reason ?? "", [], []) { Error = "refused" });
                    }
                }

                throw Refusal(method, url, decision.Reason);
            }

            if (reuseApproval)
            {
                scope?.Approved.Add(key);
            }
        }

        string[] secrets = [];
        if (auth != null)
        {
            string credential;
            try { credential = auth() ?? ""; }
            catch (Exception e) { throw new WebFailure(WebError.Policy, blocked: Reason("reasonNoCredential", ("host", url.Host))) { HostError = e }; } // The message may describe the secret.
            if (credential.Any(char.IsControl))
            {
                throw new WebFailure(WebError.Policy, blocked: Reason("reasonBadCredential", ("host", url.Host)));
            }

            if (credential.Length > 0)
            {
                sent.Add(new("Authorization", credential));
            }

            secrets = ApiCommandExtensions.SecretsOf(credential);
        }

        WebExchange exchange;
        if (this._replay != null)
        {
            exchange = this.NextRecorded(method, url.ToString());
        }
        else
        {
            // Read past the cap by the length of the longest secret, so a credential cut in half at the cap is still scrubbed.
            long cap = this.Policy.MaxResponseBytes + (secrets.Length > 0 ? secrets[0].Length : 0);
            exchange = await this.ExchangeAsync(url, method, sent, body, timeout, cap, ct).ConfigureAwait(false);
            // From a host with a credential, nothing of a cut body is kept, since the cut may split the credential.
            if (auth != null && exchange is { Status: not 0, Error: not null })
            {
                exchange = exchange with { Status = 0, Reason = "", Headers = [], Body = [] };
            }
            // A compressed body would pass the scrub and be decoded later (by curl --compressed or gunzip), so decode it first.
            if (auth != null && exchange.Status != 0)
            {
                exchange = Decoded(exchange, cap);
            }

            if (exchange.Status != 0 && secrets.Length > 0)
            {
                exchange = exchange with { Headers = [.. exchange.Headers.Select(h => new KeyValuePair<string, string>(h.Key, Scrub(h.Value, secrets)))], Body = ScrubBytes(exchange.Body, secrets) };
            }
        }
        lock (this._log)
        {
            this._log.Add(exchange);
        }

        if (exchange.Status != 0)
        {
            this.Labels?.Read(this.Policy.Label, $"{url.Scheme}://{url.HostForUrl}"); // What the command writes from here on carries the web's label.
        }

        if (exchange.Error is { } error && exchange.Status == 0)
        {
            throw new WebFailure(Enum.Parse<WebError>(error == "blocked" ? "Resolve" : error, ignoreCase: true), url.Host, url.Port,
                error == "blocked" ? this.Explain(Reason("reasonResolvesPrivate", ("host", url.Host))) : null)
            { Detail = ((long)timeout.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }

        bool truncated = exchange.Body.Length > this.Policy.MaxResponseBytes;
        return new(url, method, exchange.Status, exchange.Reason, [.. exchange.Headers], truncated ? exchange.Body[..(int)this.Policy.MaxResponseBytes] : exchange.Body, truncated) { Error = exchange.Error };
    }

    /// <summary>
    /// Takes the next recorded exchange when it is a refusal of this request, and returns its reason ("" for none); otherwise
    /// returns <see langword="null"/> and takes nothing.
    /// </summary>
    private string? RecordedRefusal(string method, string url)
    {
        lock (this._log)
        {
            if (this._replayAt < this._replay!.Count && this._replay[this._replayAt] is { Error: "refused" } next && next.Method == method && next.Url == url)
            {
                this._replayAt++;
                return next.Reason;
            }
        }

        return null;
    }

    private WebExchange NextRecorded(string method, string url)
    {
        lock (this._log)
        {
            if (this._replayAt < this._replay!.Count && this._replay[this._replayAt] is var next && next.Method == method && next.Url == url) { this._replayAt++; return next; }
        }
        throw new WebFailure(WebError.Replay) { Detail = $"{method} {url}" };
    }

    private async Task<WebExchange> ExchangeAsync(WebUrl url, string method, List<KeyValuePair<string, string>> headers, byte[]? body, TimeSpan timeout, long cap, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(url.ToString()));
        if (body != null)
        {
            request.Content = new ByteArrayContent(body);
        }

        foreach (var (name, value) in headers)
        {
            bool content = name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase);
            if (content) { request.Content ??= new ByteArrayContent([]); request.Content.Headers.Remove(name); }
            if (!(content ? request.Content!.Headers.TryAddWithoutValidation(name, value) : request.Headers.TryAddWithoutValidation(name, value)))
            {
                throw new WebFailure(WebError.BadHeader);
            }
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        WebExchange Failed(string kind) => new(method, url.ToString(), 0, "", [], []) { Error = kind };
        try
        {
            using var response = await this._client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            var list = new List<KeyValuePair<string, string>>();
            foreach (var h in response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated))
            {
                foreach (var v in h.Value)
                {
                    list.Add(new(h.Key, v));
                }
            }

            if (list.Sum(h => h.Key.Length + h.Value.Length + 4) > MaxHeaderBytes)
            {
                return Failed("recv");
            }

            if (list.Any(h => h.Value.AsSpan().IndexOfAny('\0', '\u2400') >= 0))
            {
                return Failed("weird"); // As curl does, and as Node's parser does.
            }

            var buffer = new MemoryStream();
            string? cut = null;
            if (method != "HEAD")
            {
                var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                await using var streamDisposal = stream.ConfigureAwait(false);
                var chunk = new byte[16384];
                try
                {
                    for (int n; buffer.Length <= cap && (n = await stream.ReadAsync(chunk, limit.Token).ConfigureAwait(false)) > 0;)
                    {
                        buffer.Write(chunk, 0, (int)Math.Min(n, cap + 1 - buffer.Length));
                    }
                }
                // A body that ended early keeps what came. Nothing is kept of a malformed body (with a bad chunk size, .NET
                // loses the bytes of the read that finds it) or of a reset one.
                catch (HttpIOException e) when (e.HttpRequestError == HttpRequestError.ResponseEnded) { cut = "partial"; }
                catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset }) { cut = "reset"; }
            }
            return new(method, url.ToString(), (int)response.StatusCode, response.ReasonPhrase ?? "", list, buffer.ToArray()) { Error = cut };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Failed("timeout"); }
        catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse)
        {
            // The connection closed before a status line, or sent a status line or header that cannot be read.
            return Failed(e.HttpRequestError == HttpRequestError.ResponseEnded ? "empty" : "weird");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException or AuthenticationException or WebFailure)
        {
            for (Exception? x = e; x != null; x = x.InnerException)
            {
                if (x is WebFailure f)
                {
                    return Failed(f.Blocked != null ? "blocked" : f.Kind.ToString().ToLowerInvariant());
                }

                if (x is AuthenticationException)
                {
                    return Failed("tls");
                }

                if (x is SocketException s)
                {
                    return Failed(s.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain ? "resolve" : s.SocketErrorCode == SocketError.TimedOut ? "timeout" : "connect");
                }
            }
            return Failed("recv");
        }
    }

    /// <summary>
    /// Undoes the body's gzip or deflate Content-Encoding (to at most <paramref name="cap"/> + 1 bytes, so the cap still
    /// shows) and removes that header and Content-Length. Another encoding, or corrupt data, becomes a "recv" failure.
    /// </summary>
    private static WebExchange Decoded(WebExchange x, long cap)
    {
        var encoding = x.Headers.FirstOrDefault(h => h.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)).Value?.Trim().ToLowerInvariant();
        if (encoding is null or "" or "identity")
        {
            return x;
        }

        var body = encoding is "gzip" or "x-gzip" or "deflate" ? (x.Body.Length == 0 ? [] : Inflate(x.Body, encoding != "deflate", cap + 1)) : null;
        if (body == null)
        {
            return x with { Status = 0, Reason = "", Headers = [], Body = [], Error = x.Error ?? "recv" };
        }

        return x with
        {
            Body = body,
            Headers = [.. x.Headers.Where(h => !h.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) && !h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))],
        };
    }

    /// <summary>
    /// Decodes gzip, or zlib-wrapped deflate, to at most <paramref name="max"/> bytes; anything more is cut.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="null"/> when the data is corrupt. When <paramref name="whole"/> is set, it also returns
    /// <see langword="null"/> when the stream stops before its end (its trailer does not match what was decoded), because a stream
    /// cut short decodes to a prefix that may end inside a credential. <c>curl --compressed</c> decodes what came.
    /// </remarks>
    internal static byte[]? Inflate(byte[] data, bool gzip, long max, bool whole = true)
    {
        byte[] output;
        try
        {
            using var input = new MemoryStream(data);
            using Stream z = gzip ? new GZipStream(input, CompressionMode.Decompress) : new ZLibStream(input, CompressionMode.Decompress);
            var buffer = new MemoryStream();
            var chunk = new byte[16384];
            for (int n; buffer.Length < max && (n = z.Read(chunk)) > 0;)
            {
                buffer.Write(chunk, 0, (int)Math.Min(n, max - buffer.Length));
            }

            output = buffer.ToArray();
        }
        catch (InvalidDataException) { return null; }
        if (!whole || output.Length >= max)
        {
            return output; // At the cap the rest is not decoded, and it would be cut anyway.
        }
        // .NET stops quietly where a cut stream ends, so check the trailer: gzip's CRC-32 and length, or zlib's Adler-32.
        var t = data.AsSpan();
        bool ok = gzip ? t.Length >= 18 && BinaryPrimitives.ReadUInt32LittleEndian(t[^8..]) == Crc32(output) && BinaryPrimitives.ReadUInt32LittleEndian(t[^4..]) == (uint)output.Length
            : t.Length >= 6 && BinaryPrimitives.ReadUInt32BigEndian(t[^4..]) == Adler32(output);
        return ok ? output : null;
    }

    private static readonly uint[] s_crcTable = [.. Enumerable.Range(0, 256).Select(n => { uint c = (uint)n; for (int k = 0; k < 8; k++) { c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; } return c; })];
    internal static uint Crc32(byte[] data) { uint c = 0xFFFFFFFF; foreach (var b in data) { c = s_crcTable[(c ^ b) & 0xFF] ^ (c >> 8); } return ~c; }
    private static uint Adler32(byte[] data) { uint a = 1, b = 0; foreach (var x in data) { a = (a + x) % 65521; b = (b + a) % 65521; } return b << 16 | a; }

    private static string Scrub(string s, string[] secrets) => secrets.Aggregate(s, (t, secret) => t.Replace(secret, "[REDACTED]", StringComparison.Ordinal));

    private static byte[] ScrubBytes(byte[] data, string[] secrets)
    {
        foreach (var secret in secrets)
        {
            var needle = Encoding.UTF8.GetBytes(secret);
            if (data.AsSpan().IndexOf(needle) < 0)
            {
                continue;
            }

            var output = new MemoryStream();
            var rest = data.AsSpan();
            for (int i; (i = rest.IndexOf(needle)) >= 0; rest = rest[(i + needle.Length)..]) { output.Write(rest[..i]); output.Write("[REDACTED]"u8); }
            output.Write(rest);
            data = output.ToArray();
        }
        return data;
    }

    /// <summary>
    /// Resolves the name once, refuses it if any address is internal, and connects to an address it checked. The TLS
    /// handshake and Host header still use the name, and nothing resolves it a second time, which defeats DNS rebinding.
    /// </summary>
    private static async ValueTask<Stream> ConnectPinnedAsync(SocketsHttpConnectionContext context, Func<string, IPAddress[]>? resolve, bool allowLoopback, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        IPAddress[] addresses;
        try { addresses = resolve?.Invoke(host) ?? await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false); }
        catch (SocketException) { throw new WebFailure(WebError.Resolve, host); }
        if (addresses.Length == 0)
        {
            throw new WebFailure(WebError.Resolve, host);
        }

        foreach (var a in addresses)
        {
            var bytes = (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).GetAddressBytes();
            if (WebAddresses.IsBlocked(bytes) && !(allowLoopback && IPAddress.IsLoopback(a)))
            {
                throw new WebFailure(WebError.Resolve, host, blocked: "private");
            }
        }
        foreach (var a in addresses)
        {
            var socket = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(new IPEndPoint(a, context.DnsEndPoint.Port), ct).ConfigureAwait(false); return new NetworkStream(socket, ownsSocket: true); }
            catch (SocketException) { socket.Dispose(); }
        }
        throw new WebFailure(WebError.Connect, host);
    }

    /// <summary>
    /// Sends <paramref name="method"/> to <paramref name="url"/>, following redirects when <paramref name="follow"/> is set (up to
    /// <paramref name="maxRedirects"/>, never more than the policy allows), and checks each hop again. <paramref name="onHop"/>
    /// sees every response, the final one included. With <paramref name="credentialToOriginOnly"/> the policy's credential goes
    /// only to hops on the first URL's origin (a page's script must not reach another site's credential through a redirect).
    /// Throws <see cref="WebFailure"/>.
    /// </summary>
    public async Task<(WebResponse Response, int Redirects)> FetchAsync(WebUrl url, string method, string? forcedMethod, List<KeyValuePair<string, string>> headers, byte[]? body,
        bool follow, int maxRedirects, TimeSpan timeout, Action<WebResponse>? onHop, CancellationToken ct, bool credential = true, bool credentialToOriginOnly = false, EffectScope? scope = null)
    {
        int limit = maxRedirects < 0 ? this.Policy.MaxRedirects : Math.Min(maxRedirects, this.Policy.MaxRedirects);
        var origin = (url.Scheme, url.Host, url.Port);
        for (int redirects = 0; ; redirects++)
        {
            // The agent's own Authorization and Cookie headers stay with the origin it gave them for, as curl does.
            var hopHeaders = (url.Scheme, url.Host, url.Port) == origin ? headers
                : headers.Where(h => !h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) && !h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)).ToList();
            bool hopCredential = credential && (!credentialToOriginOnly || (url.Scheme, url.Host, url.Port) == origin);
            var response = await this.SendAsync(url, forcedMethod ?? method, hopHeaders, body, timeout, ct, hopCredential, scope, reuseApproval: redirects == 0).ConfigureAwait(false);
            onHop?.Invoke(response);
            if (!follow || response.Error != null || response.Status is not (301 or 302 or 303 or 307 or 308) || response.Header("Location") is not { Length: > 0 } location)
            {
                return (response, redirects);
            }

            if (redirects >= limit)
            {
                throw new WebFailure(WebError.Redirects, url.Host, url.Port) { Detail = limit.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            }

            url = url.Resolve(location);
            if (response.Status == 303 && method != "HEAD" || response.Status is 301 or 302 && method == "POST")
            {
                method = "GET";
                body = null;
                headers = headers.Where(h => !h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }
    }
}

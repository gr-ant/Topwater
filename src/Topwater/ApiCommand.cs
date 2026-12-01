// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Describes one HTTP API that the agent may call through <see cref="ApiCommandExtensions.RegisterApi"/>.
/// </summary>
/// <remarks>
/// The agent picks the API by its alias and supplies only a path under <see cref="BaseUrl"/>; the host, scheme, port and
/// credential are fixed here.
/// </remarks>
/// <param name="baseUrl">The URL every request goes under.</param>
public sealed class ApiEndpoint(string baseUrl)
{
    /// <summary>
    /// Gets the URL every request goes under. It must use https unless <see cref="AllowHttp"/> is set.
    /// </summary>
    public string BaseUrl { get; } = baseUrl;
    /// <summary>
    /// Gets what the API is for, which the command's help lists with its alias.
    /// </summary>
    public string? Description { get; init; }
    /// <summary>
    /// Gets the function that returns the credential header's value, such as <c>"Bearer " + token</c>.
    /// </summary>
    /// <remarks>
    /// It is called in host code for every request, and its value is never shown to the agent.
    /// </remarks>
    public Func<string>? Auth { get; init; }
    /// <summary>
    /// Gets the name of the header that <see cref="Auth"/> fills, such as <c>"X-Api-Key"</c>.
    /// </summary>
    public string AuthHeader { get; init; } = "Authorization";
    /// <summary>
    /// Gets the HTTP methods the agent may use. By default only <c>GET</c> is allowed, so access is read-only.
    /// </summary>
    public IReadOnlyList<string> Methods { get; init; } = ["GET"];
    /// <summary>
    /// Gets the HTTP methods the agent may use only after <see cref="ShellOptions.EffectApprover"/> approves each request.
    /// </summary>
    /// <remarks>
    /// A method listed here is allowed even when <see cref="Methods"/> leaves it out. The request waits after every other check
    /// and before <see cref="Auth"/> is called; a no is final for the rest of the call. The list is empty by default, and
    /// <see cref="ApiCommandExtensions.RegisterApi"/> refuses a list when the shell has no approver.
    /// </remarks>
    [Experimental("TW005")]
    public IReadOnlyList<string> ApprovalMethods { get; init; } = [];
    /// <summary>
    /// Gets the label of what the endpoint returns, when <see cref="ShellOptions.Labels"/> tracks labels. The default is
    /// <see cref="DataLabel.Untrusted"/>, since an API often returns what outside parties wrote (issues, comments, mail).
    /// </summary>
    [Experimental("TW006")]
    public DataLabel Label { get; init; } = DataLabel.Untrusted;
    /// <summary>
    /// Gets the most a request to the endpoint may carry, when <see cref="ShellOptions.Labels"/> tracks labels. The default
    /// accepts public data of any integrity.
    /// </summary>
    /// <remarks>
    /// The check covers the whole request (path, query, headers and body) and runs before any approval. See docs/labels.md.
    /// </remarks>
    [Experimental("TW006")]
    public DataLabel Accepts { get; init; } = DataLabel.Untrusted;
    /// <summary>
    /// Gets the allowed path prefixes, relative to the base URL, which are checked after <c>.</c> and <c>..</c> are resolved.
    /// </summary>
    /// <remarks>
    /// When <see langword="null"/>, every path under the base URL is allowed.
    /// </remarks>
    public IReadOnlyList<string>? Paths { get; init; }
    /// <summary>
    /// Gets a value indicating whether a plain <c>http://</c> base URL is permitted, as for a local test server.
    /// </summary>
    /// <remarks>
    /// The credential then travels unencrypted.
    /// </remarks>
    public bool AllowHttp { get; init; }
    /// <summary>
    /// Gets the longest time one request may take; past it, the command fails.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>
    /// Gets the most bytes of a response body that are kept; anything beyond it is dropped, with a note on standard error.
    /// </summary>
    public int MaxResponseBytes { get; init; } = 1_000_000;
}

/// <summary>
/// Provides extension methods that give the agent HTTP APIs through one command (<see cref="RegisterApi"/>).
/// </summary>
public static class ApiCommandExtensions
{
    // Headers that cannot carry a credential, change the destination or smuggle in a second request.
    private static readonly string[] s_allowedHeaders = ["Accept", "Accept-Language", "Content-Type", "If-Match", "If-None-Match"];
    private const int MaxRequestBytes = WebSession.MaxRequestBytes; // shortcut: The upload cap is fixed; make it an ApiEndpoint option when a host needs bigger uploads.

    private static readonly HttpClient s_defaultClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Registers <paramref name="program"/>, such as <c>api</c>, so that the agent can call the given HTTP APIs by alias, as in
    /// <c>api get jira /issue/PROJ-1</c>.
    /// </summary>
    /// <param name="shell">The shell to register the command in.</param>
    /// <param name="program">The name of the command.</param>
    /// <param name="endpoints">The APIs the command can call, keyed by alias.</param>
    /// <param name="handler">
    /// The handler that sends the requests, for tests or proxies, or <see langword="null"/> for the default. It must not follow
    /// redirects itself.
    /// </param>
    /// <returns>The same <paramref name="shell"/>, so that calls can be chained.</returns>
    /// <remarks>
    /// <para>
    /// The credential is added in host code and scrubbed from what comes back. The agent can only choose an alias, an allowed
    /// method, and a path under the base URL that matches <see cref="ApiEndpoint.Paths"/>.
    /// </para>
    /// <para>
    /// Redirects are never followed: a 3xx response is reported with its Location header and exit code 1.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// An endpoint's base URL is not an absolute https URL (or http with <see cref="ApiEndpoint.AllowHttp"/>), or contains user
    /// info, a query or a fragment; an endpoint has an invalid method or credential header; an endpoint lists
    /// <see cref="ApiEndpoint.ApprovalMethods"/> and <see cref="ShellOptions.EffectApprover"/> is not set; or
    /// <paramref name="handler"/> follows redirects.
    /// </exception>
    public static Shell RegisterApi(this Shell shell, string program, IReadOnlyDictionary<string, ApiEndpoint> endpoints, HttpMessageHandler? handler = null)
    {
        var bases = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var (alias, e) in endpoints)
        {
            if (!Uri.TryCreate(e.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && !(e.AllowHttp && uri.Scheme == Uri.UriSchemeHttp))
            {
                throw new ArgumentException($"{alias}: the base URL must be an absolute https:// URL (set AllowHttp for http://)", nameof(endpoints));
            }

            if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            {
                throw new ArgumentException($"{alias}: the base URL must not contain user info, a query or a fragment", nameof(endpoints));
            }

            if (e.Methods.Concat(e.ApprovalMethods).Any(m => m is null || !IsToken(m)) || BadAuthHeader(e.AuthHeader))
            {
                throw new ArgumentException($"{alias}: invalid method or credential header", nameof(endpoints));
            }

            if (e.ApprovalMethods.Count > 0 && shell.Options.EffectApprover is null)
            {
                throw new ArgumentException($"{alias}: ApprovalMethods needs ShellOptions.EffectApprover", nameof(endpoints));
            }

            bases[alias] = uri;
        }
        for (var h = handler; h != null; h = (h as DelegatingHandler)?.InnerHandler)
        {
            if (h is HttpClientHandler { AllowAutoRedirect: true } or SocketsHttpHandler { AllowAutoRedirect: true })
            {
                throw new ArgumentException("the handler follows redirects, which would send the credential to wherever they point; set AllowAutoRedirect = false", nameof(handler));
            }
        }

        var client = handler is null ? s_defaultClient : new HttpClient(handler, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

        string Help()
        {
            var sb = new StringBuilder("Call this application's HTTP APIs. Credentials are added for you.\n\n");
            sb.Append($"Usage: {program} METHOD ENDPOINT PATH [options]\n  e.g. {program} get {endpoints.Keys.FirstOrDefault() ?? "NAME"} /path --query key=value | jq .\n\nEndpoints:\n");
            foreach (var (alias, e) in endpoints)
            {
                sb.Append($"  {alias}  {e.Description}\n      {bases[alias].AbsoluteUri.TrimEnd('/')}  methods: {string.Join(", ", AllMethods(e))}");
                sb.Append(e.Paths is { Count: > 0 } p ? $"  paths: {string.Join(", ", p)}\n" : "\n");
            }
            sb.Append("\nOptions:\n");
            sb.Append("  -d, --data BODY        request body; @FILE reads a file, - reads stdin (Content-Type defaults to application/json)\n");
            sb.Append("  -q, --query KEY=VALUE  add a query parameter (repeatable)\n");
            sb.Append($"  -H, --header 'NAME: VALUE'  one of {string.Join(", ", s_allowedHeaders)}\n");
            sb.Append("  -i, --include          print the status line and response headers before the body\n");
            sb.Append("\nThe response body goes to stdout. A status outside 2xx exits 1 with the status on stderr; redirects are not followed.\n");
            return sb.ToString();
        }

        return shell.Register(program, async ctx =>
        {
            var args = ctx.Args;
            if (args.Count == 0 || args.Any(a => a is "--help" or "-h") || args[0] == "help") { ctx.Stdout.Write(Help()); return 0; }
            int Usage(string message)
            {
                ctx.Stderr.WriteLine($"{program}: {message}");
                ctx.Stderr.WriteLine($"Try `{program} --help`.");
                return 2;
            }

            var positional = new List<string>();
            var query = new List<string>();
            var headers = new List<(string Name, string Value)>();
            string? data = null;
            bool include = false;
            for (int i = 0; i < args.Count; i++)
            {
                string arg = args[i], flag = arg, inline = "";
                int eq = arg.IndexOf('=');
                bool hasInline = arg.StartsWith("--") && eq > 0;
                if (hasInline) { flag = arg[..eq]; inline = arg[(eq + 1)..]; }
                string? Next() => hasInline ? inline : ++i < args.Count ? args[i] : null;
                switch (flag)
                {
                    case "-i" or "--include": include = true; break;
                    case "-d" or "--data":
                        if ((data = Next()) is null)
                        {
                            return Usage($"{flag} needs a value");
                        }

                        break;
                    case "-q" or "--query":
                        if (Next() is not { } kv || kv.IndexOf('=') is not (var at and > 0))
                        {
                            return Usage($"{flag} expects KEY=VALUE");
                        }
                        // Escaped, so that a value cannot add parameters, a fragment or a line break.
                        query.Add(Uri.EscapeDataString(kv[..at]) + "=" + Uri.EscapeDataString(kv[(at + 1)..]));
                        break;
                    case "-H" or "--header":
                        if (Next() is not { } hv || hv.IndexOf(':') is not (var colon and > 0))
                        {
                            return Usage($"{flag} expects 'NAME: VALUE'");
                        }

                        var name = s_allowedHeaders.FirstOrDefault(h => h.Equals(hv[..colon].Trim(), StringComparison.OrdinalIgnoreCase));
                        var value = hv[(colon + 1)..].Trim();
                        if (name is null)
                        {
                            return Usage($"header '{hv[..colon].Trim()}' is not allowed; allowed: {string.Join(", ", s_allowedHeaders)}");
                        }

                        if (value.Any(char.IsControl))
                        {
                            return Usage("header values cannot contain control characters");
                        }

                        headers.Add((name, value));
                        break;
                    default:
                        if (arg.StartsWith('-') && arg.Length > 1)
                        {
                            return Usage($"unknown option {arg}");
                        }

                        positional.Add(arg);
                        break;
                }
            }
            if (positional.Count != 3)
            {
                return Usage("expected METHOD ENDPOINT PATH, e.g. " + $"`{program} get {endpoints.Keys.FirstOrDefault() ?? "NAME"} /path`");
            }

            var (method, alias, path) = (positional[0].ToUpperInvariant(), positional[1], positional[2]);
            if (!endpoints.TryGetValue(alias, out var ep))
            {
                return Usage($"unknown endpoint '{alias}'; endpoints: {string.Join(", ", endpoints.Keys)}");
            }

            if (!IsToken(method) || !AllMethods(ep).Contains(method))
            {
                return Usage($"{method} is not allowed for {alias}; allowed: {string.Join(", ", AllMethods(ep))}");
            }

            var baseUri = bases[alias];
            if (BuildUri(baseUri, ep.Paths, path, query) is not { } uri)
            {
                return Usage($"path '{Printable(path)}' is not allowed for {alias}" + (ep.Paths is { Count: > 0 } ps ? $"; allowed: {string.Join(", ", ps)}" : ""));
            }

            byte[]? body = null;
            if (data is not null)
            {
                try
                {
                    body = data == "-" ? ByteText.Encode(ctx.StdinText)
                        : data.StartsWith('@') ? ctx.Fs.ReadAllBytes(ctx.ResolvePath(data[1..]))
                        : Encoding.UTF8.GetBytes(data);
                }
                catch (Exception e) when (e is ShellException or IOException or UnauthorizedAccessException) { return Usage(e.Message); }
                if (body.Length > MaxRequestBytes)
                {
                    return Usage($"the request body is {body.Length} bytes; the limit is {MaxRequestBytes}");
                }
            }

            string? labelReason = null;
            if (ctx.Shell.Labels is { Active: true } labels)
            {
                bool ask = labels.Options.OnViolation == LabelViolationAction.Ask;
                var sink = $"{program} {alias}";
                if (labels.Check(labels.Current, ep.Accepts, sink, (source, label, accepts) =>
                    CommandSpec.Message("curl", "reasonLabel", ("source", source), ("label", label), ("sink", sink), ("accepts", accepts)), ask) is { } blocked)
                {
                    if (!ask)
                    {
                        labels.NoteBlocked($"{program}: blocked: {blocked}");
                        ctx.Stderr.WriteLine($"{program}: blocked: {blocked}");
                        return 2; // As for a method that is not allowed.
                    }

                    labelReason = blocked;
                }
            }

            if (labelReason != null || ep.ApprovalMethods.Any(m => m.Equals(method, StringComparison.OrdinalIgnoreCase)))
            {
                // The headers as they will be sent, without the credential, which Auth supplies after the yes.
                var outgoing = headers.Select(h => new KeyValuePair<string, string>(h.Name, h.Value)).ToList();
                if (body is not null && !headers.Any(h => h.Name == "Content-Type"))
                {
                    outgoing.Insert(0, new("Content-Type", "application/json"));
                }

                var effect = EffectGate.Request(EffectKind.Api, program, method, uri.AbsoluteUri, body, ctx, outgoing) with { LabelReason = labelReason };
                var decision = await ctx.Shell.Effects.AskAsync(effect, ctx.CancellationToken).ConfigureAwait(false);
                if (!decision.Approved)
                {
                    ctx.Stderr.WriteLine($"{program}: " + EffectGate.Refused($"{method} {alias} {Printable(path)}", decision.Reason));
                    return 2; // As for a method that is not allowed.
                }
            }

            string credential;
            try { credential = ep.Auth?.Invoke() ?? ""; }
            catch (Exception e)
            {
                ctx.Shell.ReportHostError(e); // The message may describe the secret, so it is for the host to see, not the model.
                ctx.Stderr.WriteLine($"{program}: the credentials for {alias} are not available");
                return 1;
            }
            var secrets = SecretsOf(credential);
            string Scrub(string s) => secrets.Aggregate(s, (t, secret) => t.Replace(secret, "[REDACTED]", StringComparison.Ordinal));

            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            }
            foreach (var (name, value) in headers)
            {
                if (name == "Content-Type") { request.Content ??= new ByteArrayContent([]); request.Content.Headers.Remove(name); }
                if (!(name == "Content-Type" ? request.Content!.Headers.TryAddWithoutValidation(name, value) : request.Headers.TryAddWithoutValidation(name, value)))
                {
                    return Usage($"invalid {name} header");
                }
            }
            if (credential.Length > 0 && (credential.Any(char.IsControl) || !request.Headers.TryAddWithoutValidation(ep.AuthHeader, credential)))
            { ctx.Stderr.WriteLine($"{program}: the credentials for {alias} are not a valid header value"); return 1; }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
            timeout.CancelAfter(ep.Timeout);
            ctx.Shell.Labels?.Read(ep.Label, $"{program} {alias}"); // What the command writes from here on carries the endpoint's label.
            string text;
            HttpResponseMessage response;
            bool truncated;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                using (response)
                {
                    // Read past the cap by the length of the longest secret, so that a credential cut in half at the cap is still scrubbed.
                    int limit = ep.MaxResponseBytes + (secrets.Length > 0 ? secrets[0].Length : 0);
                    var buffer = new MemoryStream();
                    var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    await using (stream.ConfigureAwait(false))
                    {
                        var chunk = new byte[16384];
                        for (int n; buffer.Length <= limit && (n = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0;)
                        {
                            buffer.Write(chunk, 0, (int)Math.Min(n, limit + 1 - buffer.Length));
                        }
                    }
                    var bytes = buffer.ToArray();
                    // A compressed body would hide the credential from the scrub, so decode it first, within the same cap.
                    var encoding = string.Join(",", response.Content.Headers.ContentEncoding).Trim().ToLowerInvariant();
                    if (encoding is not ("" or "identity"))
                    {
                        bytes = (encoding is "gzip" or "x-gzip" or "deflate" ? WebSession.Inflate(bytes, encoding != "deflate", limit + 1) : null)
                            ?? throw new HttpRequestException($"unsupported content encoding {encoding}");
                    }

                    truncated = bytes.Length > ep.MaxResponseBytes;
                    text = Scrub(Encoding.UTF8.GetString(bytes));
                    if (truncated && text.Length > ep.MaxResponseBytes)
                    {
                        text = text[..ep.MaxResponseBytes];
                    }
                }
            }
            catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { ctx.Stderr.WriteLine($"{program}: {alias} did not answer within {ep.Timeout.TotalSeconds:0.#} s"); return 1; }
            catch (Exception e)
            {
                ctx.Shell.ReportHostError(e);
                var reason = e is HttpRequestException ? (e.InnerException?.Message ?? e.Message) : e.GetType().Name;
                ctx.Stderr.WriteLine(Scrub($"{program}: {method} {alias} {Printable(path)} failed: {reason.ReplaceLineEndings(" ")}"));
                return 1;
            }

            int status = (int)response.StatusCode;
            var statusLine = $"HTTP {status} {response.ReasonPhrase}".TrimEnd();
            if (include)
            {
                var sb = new StringBuilder(statusLine).Append('\n');
                foreach (var h in response.Headers.Concat(response.Content.Headers))
                {
                    sb.Append(h.Key).Append(": ").Append(string.Join(", ", h.Value)).Append('\n');
                }

                ctx.Stdout.Write(Scrub(sb.Append('\n').ToString()));
            }
            ctx.Stdout.Write(text.Length == 0 || text.EndsWith('\n') ? text : text + "\n");
            if (truncated)
            {
                ctx.Shell.NoteTruncated(program);
                ctx.Stderr.WriteLine($"{program}: response truncated at {ep.MaxResponseBytes} bytes");
            }

            if (status is >= 200 and < 300)
            {
                return truncated ? 1 : 0;
            }

            ctx.Stderr.WriteLine(Scrub(status is >= 300 and < 400
                ? $"{program}: {statusLine} (redirect to {response.Headers.Location?.OriginalString ?? "nowhere"} not followed)"
                : $"{program}: {statusLine}"));
            return 1;
        }, $"call HTTP APIs ({string.Join(", ", endpoints.Keys)}); run `{program} --help`", $"{program} METHOD ENDPOINT PATH [options]");
    }

    /// <summary>
    /// Returns what to scrub from responses: the credential and the token after its scheme, longest first.
    /// </summary>
    internal static string[] SecretsOf(string credential) =>
        new[] { credential, credential.IndexOf(' ') is var sp and > 0 ? credential[(sp + 1)..].Trim() : "" }
            .Where(s => s.Length >= 8).Distinct().OrderByDescending(s => s.Length).ToArray();  // A very short "secret" would shred ordinary output.

    private static bool IsToken(string s) => s.Length > 0 && s.All(char.IsAsciiLetter);
    private static List<string> AllMethods(ApiEndpoint e) => e.Methods.Concat(e.ApprovalMethods).Select(m => m.ToUpperInvariant()).Distinct().ToList();
    // The agent may set the allowed headers, so the credential cannot live in one of them.
    private static bool BadAuthHeader(string name) => name.Length == 0 || name.Any(c => c <= ' ' || c >= 127 || c == ':') ||
        s_allowedHeaders.Contains(name, StringComparer.OrdinalIgnoreCase) || name.Equals("Host", StringComparison.OrdinalIgnoreCase);
    private static string Printable(string s) => new(s.Select(c => char.IsControl(c) ? '?' : c).ToArray());

    /// <summary>
    /// Builds the URL for <paramref name="path"/> under <paramref name="baseUri"/>, or returns <see langword="null"/> when the
    /// path could reach anything else: another origin, a place above the base path, or a place outside the allowed prefixes.
    /// </summary>
    private static Uri? BuildUri(Uri baseUri, IReadOnlyList<string>? allowed, string path, IEnumerable<string> extraQuery)
    {
        int q = path.IndexOf('?');
        string rawPath = q < 0 ? path : path[..q], rawQuery = q < 0 ? "" : path[(q + 1)..];
        // Require a single leading slash and nothing that can start an authority, user info, a fragment or a second line.
        if (!rawPath.StartsWith('/') || rawPath.StartsWith("//") || path.Any(c => c is '\\' or '@' or '#' || char.IsControl(c) || c > 127))
        {
            return null;
        }

        if (rawQuery.Contains('%') && !IsCleanlyEscaped(rawQuery))
        {
            return null;
        }

        var segments = new List<string>();
        var parts = rawPath[1..].Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            var seg = parts[i];
            if (seg.Length == 0 && i < parts.Length - 1)
            {
                return null;  // A "//" anywhere could be read as an authority.
            }

            if (seg.Contains('%') && !IsCleanlyEscaped(seg))
            {
                return null;
            }

            var decoded = Uri.UnescapeDataString(seg);
            // Decoded once and checked, so that %2e%2e, %2f and double-encoded (%252e) tricks cannot reach a server that decodes again.
            if (decoded.Contains('/') || decoded.Contains('%') || decoded.Any(c => c == '\\' || char.IsControl(c)))
            {
                return null;
            }

            var dots = decoded.Split(';')[0];
            if (dots is "." or "..")
            {
                if (dots != decoded)
                {
                    return null;  // Some Java servers treat "..;" as "..".
                }

                if (dots == "..") { if (segments.Count == 0) { return null; } segments.RemoveAt(segments.Count - 1); }
                if (i == parts.Length - 1)
                {
                    segments.Add("");   // "/a/." is the directory "/a/".
                }

                continue;
            }
            segments.Add(seg);
        }
        var relative = "/" + string.Join('/', segments);
        if (allowed is { Count: > 0 } && !allowed.Any(p => UnderPrefix(relative, p)))
        {
            return null;
        }

        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var queryText = string.Join('&', new[] { rawQuery }.Where(s => s.Length > 0).Concat(extraQuery));
        var text = baseUri.GetLeftPart(UriPartial.Authority) + basePath + relative + (queryText.Length > 0 ? "?" + queryText : "");
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return null;
        }
        // Belt and braces: whatever the parsing above missed, the result must still be the same origin under the base path.
        bool same = uri.Scheme == baseUri.Scheme && uri.IdnHost == baseUri.IdnHost && uri.Port == baseUri.Port && uri.UserInfo.Length == 0
            && (uri.AbsolutePath == basePath || uri.AbsolutePath.StartsWith(basePath + "/", StringComparison.Ordinal));
        return same ? uri : null;
    }

    /// <summary>
    /// Returns whether every <c>%</c> in <paramref name="s"/> starts a valid escape.
    /// </summary>
    private static bool IsCleanlyEscaped(string s)
    {
        for (int i = s.IndexOf('%'); i >= 0; i = s.IndexOf('%', i + 1))
        {
            if (i + 2 >= s.Length || !Uri.IsHexDigit(s[i + 1]) || !Uri.IsHexDigit(s[i + 2]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Matches a prefix on whole segments: <c>/search</c> allows <c>/search</c> and <c>/search/x</c> but not <c>/searchadmin</c>.
    /// </summary>
    private static bool UnderPrefix(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.Ordinal) && (prefix.EndsWith('/') || path.Length == prefix.Length || path[prefix.Length] == '/');
}

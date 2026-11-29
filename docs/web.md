# Web access

The machine has no network unless you allow one. `AllowWeb` lets the agent's `curl` and `wget` reach the sites you
list, and nothing else. The command line tool `topwater` has no option for it: its machine stays offline.

- [Allowing sites](#allowing-sites)
- [curl and wget](#curl-and-wget)
- [Blocked requests](#blocked-requests)
- [What it guarantees](#what-it-guarantees)
- [What it does not guarantee](#what-it-does-not-guarantee)
- [Fault testing with Polly](#fault-testing-with-polly)
- [The tool description](#the-tool-description)
- [Recordings](#recordings)
- [In the browser](#in-the-browser)

## Allowing sites

`curl` and `wget` are always there, but without a policy every host fails to resolve, as on a machine with no
network. `AllowWeb` lets them reach the sites you list:

```csharp
shell.AllowWeb(new WebPolicy
{
    Domains = ["api.github.com", "*.wikipedia.org"],   // *.x matches subdomains of x, not x itself; name:8443 for another port
    Methods = ["GET"],                                  // the default; GET also allows HEAD
    Credentials = { ["api.github.com"] = () => $"Bearer {secrets.Get("github")}" },
});
```

```python
shell.allow_web(WebPolicy(domains=["api.github.com", "*.wikipedia.org"],
                          credentials={"api.github.com": lambda: "Bearer " + token}))
```

```ts
shell.allowWeb({ domains: ['api.github.com', '*.wikipedia.org'], credentials: { 'api.github.com': () => `Bearer ${token}` } });
```

| Option | Default | |
|---|---|---|
| `Domains` | none | host names, exact or `*.name`, on port 443 (80 for http); `name:port` allows that port instead |
| `Methods` | `GET` | |
| `ApprovalMethods` (C#, experimental) | none | methods that wait for your approver on every request; see [Approving writes](#approving-writes) |
| `Label`, `Accepts` (C#, experimental) | untrusted; public data | with [labels](labels.md) on: the label of what comes back, and the most a request may carry |
| `AllowHttp` | false | https only unless set |
| `MaxResponseBytes` | 10,000,000 | read as it streams; the command stops there (`curl` exit 63) |
| `MaxRequestsPerCall`, `MaxRequests` | 20, 500 | per tool call and per shell; every redirect counts |
| `Timeout` | 30 s | per request; the call's own limit still applies |
| `MaxRedirects` | 10 | `curl --max-redirs` and `wget --max-redirect` can only lower it |
| `Credentials` | none | the `Authorization` header for an exact host (`host:port` for another port), added in your code |
| `ExplainBlocked` | true | false: a refused host fails like an unknown one instead of saying why |
| `Handler` (`transport` in Python and TypeScript) | the network | send requests your own way (tests, proxies); must not follow redirects or keep cookies (C# refuses `AllowAutoRedirect` and `UseCookies`), and should set `UseProxy` deliberately |

Python spells the options in snake_case (`max_response_bytes`, `timeout` in seconds) and TypeScript in camelCase
(`maxResponseBytes`, `timeoutMs`). `Fork()` does not inherit web access.

## curl and wget

`curl` takes `-s -S -f --fail-with-body --fail-early -L --max-redirs -i -I -o -O -X -H -d --data-raw --data-binary
--data-urlencode --json -G -u -A -w -m --compressed -v --retry --retry-delay --retry-max-time --retry-all-errors
--retry-connrefused --proto --proto-redir` (`@file` and `@-` work as in curl; `-w` knows `http_code`, `response_code`,
`content_type`, `size_download`, `size_upload`, `size_header`, `size_request`, `speed_download`, `speed_upload`,
`url`, `url_effective`, `redirect_url`, `num_redirects`, `num_connects`, `method`, `scheme`, `http_version`,
`remote_port`, `filename_effective`, `errormsg`, `exitcode` and the `time_*` values). `wget` takes `-O` (`-O -`), `-q`,
`-nv`, `-S`, `-P`, `-nc`, `--spider`, `--header`, `--post-data`, `--post-file`, `-U`, `-T` and `--max-redirect`.
Output, error messages and exit codes match curl 8.5 and wget 1.21 on Ubuntu 24.04 for the cases in
[`tests/web`](../tests/web/README.md), recorded from the real programs; all three implementations run them.
Differences:
no progress meter, a shorter `wget` report (no Resolving/Connecting lines, dots or speeds, no retries), `-v` shows
only the request and response headers, `-k` / `--no-check-certificate` are accepted and ignored (certificates are
always checked), and so are the TLS and HTTP version options (`--tlsv1.2`, `--http1.1`, ...), progress options
(`--no-progress-meter`, `-#`, wget `--show-progress`) and wget `-t`. `curl --retry` waits as curl does (1 second,
doubling, or longer when the server's `Retry-After` asks for it) and every wait counts toward the call's time limit
(Python has no virtual clock yet, so there the waits are real, in a replay too: replaying a recording that retried takes
as long as the recording did; a clock that skipped only these waits would put `date` and file times out of step);
each try is a request under the policy's limits, and a request the policy refuses with a reason (`ExplainBlocked`) is
not sent again. `-w` times come from the shell's clock and are measured around the whole request: `time_namelookup`,
`time_connect`, `time_appconnect` and `time_pretransfer` read 0, and on a virtual clock (`StartTime`) every time
reads `0.000000` and the speeds `0`, so recordings replay exactly.

A malformed response fails the way curl fails: a body shorter than its `Content-Length`, or a chunked body cut short,
is written as far as it came and exits 18 (`transfer closed with 5 bytes remaining to read`; wget 4), and a body the
connection resets is written as far as it came and exits 56 (`Recv failure: Connection reset by peer`; wget 4); with
`--compressed` what came is decoded as far as it goes. From a host with a credential nothing of such a body is kept,
since the cut may fall inside the credential, and a compressed body is decoded for the scrub only when its stream is
whole. A longer body is cut at its `Content-Length`; interim responses (`100 Continue`, `103 Early Hints`, ...) are
skipped; a folded header line is joined to the one before; no response at all exits 52 (`Empty reply from server`).
Three differences: interim responses count toward the 64 KB header limit (a flood of them exits 56), an unreadable
status line, a header line without a colon or a NUL in a header always exits 8 (`Weird server reply`; curl says 1 for
some status lines, and wget reads them as it can), and a chunk size that is not hex exits 56 with nothing of that
body written (curl writes what came before it). A recording keeps a body that ended early with its status and `error:
"partial"` (or `"reset"`), so a replay writes the same part.

## Blocked requests

A host outside the policy says so: `curl: (6) Blocked by the web policy: evil.example is not an allowed host
(allowed: api.github.com, *.wikipedia.org)` (the first ten sites; wget exit 4), so the agent stops trying instead of
reporting a broken site. An IP address or a port that is not listed gets exit 7 the same way. A shell with no policy is
an offline machine: `curl: (6) Could not resolve host`. With `ExplainBlocked = false` a policy's refusals look like that
too. A method the policy does not allow, or a reached request limit, always says so (exit 1).

## Approving writes

C# only, experimental (`TW005`). A method in `ApprovalMethods` is allowed, but each request with it waits for your
approver at the moment it would be sent, after every other check. The agent's call waits with it, and the request goes
out only on a yes:

```csharp
var shell = new Shell(new ShellOptions
{
    EffectApprover = async (request, ct) =>
        await AskTheUserAsync($"{request.Program}: {request.Method} {request.Target}\n{request.BodyPreview}", ct)
            ? new EffectDecision(true)
            : new EffectDecision(false, "the user said no"),
});
shell.AllowWeb(new WebPolicy { Domains = ["api.example.com"], ApprovalMethods = ["POST", "PATCH"] });
```

- **What you see is what is sent.** The `EffectRequest` holds the program (`curl` or `wget`), the method, the URL as it
  is sent (`%2e%2e` and other dot segments already resolved), every header that goes out (`Headers`, one per line), the
  start of the body (`BodyPreview`, at most 4096 characters) with its full length (`BodyLength`), whether the preview
  leaves part out (`BodyTruncated`), the SHA-256 of the whole body, and the command line. Everything shown is made safe
  to show: control characters (C0 and C1), bidirectional overrides and isolates, line separators, non-ASCII spaces and
  combining marks become `\u{hex}`, and a run of more than 8 spaces becomes `\u{20}*N`, so padding cannot push a
  payload out of sight. It never holds the policy's credential, which is added after the yes. Headers matter: an
  `X-HTTP-Method-Override` or a `Content-Type` can change what a POST does, so read them with the method.
- **Fails closed.** A policy with `ApprovalMethods` and no `EffectApprover` is refused by `AllowWeb`. An approver that
  throws, returns `null` or runs past `ShellOptions.MaxApprovalWait` (5 minutes) refuses, even one that ignores its
  token: the call goes on with a no, and a late yes counts for nothing. If your cancellation token ends the wait, the
  call is cancelled.
- **A no is a policy refusal and final for the call:** `curl: (1) Blocked by the web policy: POST https://... was
  refused (the user said no). The decision is final: do not retry it or work around it`, the exit code of a method the
  policy does not allow. The same request (method, URL, headers and body) is refused again for the rest of the call without
  asking, so a loop cannot flood the user; a new call asks again.
- **Redirects ask again.** Each hop is a request and asks on its own, a 307 or 308 back to the same URL included. A
  303 that turns the request into a GET asks only if GET is on the list. One yes covers only `curl --retry` of the same
  request within one command.
- **The call's time limit stops during the wait.** `MaxCallDuration` is paused while the approver runs and goes on
  afterwards with the time that was left. The shell stays busy (other calls on it wait), and a `timeout` command around
  `curl` still counts the wait. An approver may run its own call on the shell (to look at a file, say); that call leaves
  the waiting call's time limit, request count and refusals as they were.
- **Recordings keep the decisions.** A refused request is recorded with its reason and replays as the same refusal; an
  approved one replays its response. A replay never calls the approver.

The same approver answers for [`RegisterApi`](programs.md#authenticated-api-calls) endpoints with `ApprovalMethods` and
for [tools that require approval](programs.md#mcp-servers), such as an MCP server's destructive tools. A host that
already answers Microsoft.Extensions.AI approval requests can pass `toolApprover.AsEffectApprover()` (`Topwater.AI`,
see [integrations](integrations.md#microsoftextensionsai)). Approvals check each request, not where its data came
from: the agent can still send what it read to an approved request, so read what you approve.

## What it guarantees

Even against a hostile agent:

- **Only your hosts.** The URL is parsed one way in all three implementations: user info never becomes the host
  (`https://allowed.com@evil.com/` is evil.com), IPv4 in any form (`2130706433`, `0x7f.1`, `0177.0.0.1`) is
  normalized first, and every redirect is checked like the first URL.
- **No internal addresses.** A name is resolved once; if any address is loopback, private, link-local (169.254.169.254,
  the cloud metadata service), Azure's 168.63.129.16, CGNAT, multicast, reserved, unspecified, documentation, IPv6
  unique-local, site-local, discard or ORCHID, or one of these IPv4 ranges inside IPv6 (`::ffff:`, NAT64, 6to4), the
  request is refused. Otherwise the connection goes to the
  address that was checked, while TLS and `Host` use the name, so DNS rebinding cannot swap it. IP literals are
  refused the same way, even when listed in `Domains`. No policy setting turns this off, and there is no global
  switch: the tests reach a loopback server through a test-only handler (transport) that their own shell is given. That
  is C#'s internal `WebSession.PinnedHandler(resolve, allowLoopback)`, Python's `functools.partial(pinned_transport,
  resolve=..., allow_loopback=True)` and TypeScript's `pinnedTransport({ resolve, allowLoopback })` (in `web.js`, not
  exported by the package): given a resolver or loopback, they skip the protection, so never give one to an agent's
  shell. A `Handler` (`transport`) of yours replaces the connection, and the check with it.
- **Nothing of yours leaks.** No proxy settings, cookies or default headers of your process are used. The agent's
  `Host`, `Content-Length`, `Transfer-Encoding`, `Connection` and `Proxy-*` headers are dropped, header values cannot
  hold line breaks, and its `Authorization` (and `-u`) for a host with a credential is replaced by yours. Its own
  `Authorization` and `Cookie` do not follow a redirect to another scheme, host or port.
- **The credential stays hidden,** as with [`RegisterApi`](programs.md#authenticated-api-calls): not in `-v`,
  scrubbed from response headers and bodies,
  and never stored in a recording. A host's credential goes only to the port it was given for. For such a host a
  gzip or deflate body is decoded before the scrub (another encoding fails the request), and the agent's `Range`
  and `If-Range` are dropped, so it cannot fetch the credential compressed or in pieces. The scrub finds the
  credential as written, not a transformed copy (base64, reversed, split across JSON strings): do not give a
  credential to a host that returns it in another form.
- **Bounded.** Response bytes, response headers (64 KB), request bodies (1,000,000 bytes), requests, redirects and
  time are capped. Bodies reach the virtual filesystem only through normal output and `-o`.

## What it does not guarantee

The agent can read anything on the sites you allow and send what it read elsewhere to
any allowed site with an allowed method. Keep `Methods` to `GET` unless writes are the point, and list exact hosts.

A `Handler` that connects somewhere itself skips the address check, which happens where names are resolved.

## Fault testing with Polly

How does your agent cope when a site it depends on answers 503, hangs or drops the connection? Topwater has no fault
API of its own: put a [Polly](https://www.pollydocs.org/chaos/) chaos pipeline in `WebPolicy.Handler` and the agent's
`curl` and `wget` meet the faults you choose. Polly is a dependency of your test project only, never of Topwater.

```csharp
// Polly.Core 8.3 or later: dotnet add package Polly.Core
using Polly;
using Polly.Simmy;
using Polly.Simmy.Fault;
using Polly.Simmy.Outcomes;

/// <summary>
/// Runs every request through a Polly pipeline before the handler that really sends it.
/// </summary>
internal sealed class ChaosHandler : DelegatingHandler
{
    private readonly ResiliencePipeline<HttpResponseMessage> _pipeline;

    public ChaosHandler(ResiliencePipeline<HttpResponseMessage> pipeline, HttpMessageHandler inner)
        : base(inner)
    {
        this._pipeline = pipeline;
    }

    /// <summary>
    /// A policy for api.example.com whose 2nd request gets a 503 and whose 3rd loses its connection.
    /// </summary>
    public static WebPolicy Policy(HttpMessageHandler inner)
    {
        var requests = 0;
        var chaos = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddChaosOutcome(new ChaosOutcomeStrategyOptions<HttpResponseMessage>
            {
                EnabledGenerator = _ => ValueTask.FromResult(Interlocked.Increment(ref requests) == 2),
                OutcomeGenerator = _ => ValueTask.FromResult<Outcome<HttpResponseMessage>?>(
                    Outcome.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
                InjectionRate = 1,
            })
            .AddChaosFault(new ChaosFaultStrategyOptions
            {
                EnabledGenerator = _ => ValueTask.FromResult(Volatile.Read(ref requests) == 3),
                FaultGenerator = _ => ValueTask.FromResult<Exception?>(new HttpRequestException("connection reset (injected)")),
                InjectionRate = 1,
            })
            .Build();
        return new WebPolicy { Domains = ["api.example.com"], Handler = new ChaosHandler(chaos, inner) };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return await this._pipeline.ExecuteAsync(async ct => await base.SendAsync(request, ct).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
    }
}
```

`inner` is what really sends: a stub in a unit test, or a staging server through
`new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }` (the policy refuses a handler
chain that follows redirects or keeps cookies). Like any handler of yours it replaces Topwater's connection, so the
[address check](#what-it-guarantees) is gone: point it only at hosts you trust. The agent then sees this:

```console
$ for i in 1 2 3 4; do curl -s -o /dev/null -w '%{http_code}\n' https://api.example.com/health; echo "exit $?"; done
200
exit 0
503
exit 0
000
exit 56
200
exit 0
```

The faults here are fixed by request number, so a test can assert on them. For a soak run, give each strategy a rate
instead (`.AddChaosOutcome(0.1, () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))` fails one request
in ten) or add `AddChaosLatency` to make responses slow; latency past `WebPolicy.Timeout` ends the request with
`curl` exit 28. Disk faults need no Polly: a small `ShellOptions.MaxFileSystemBytes` makes writes fail with "No space
left on device". This page's example runs as a test (`tests/Topwater.Tests/PollyChaosDocTests.cs`).

## The tool description

The default tool description follows the policy: `BashTool.DescriptionFor(shell)` (`tool_description(shell)`,
`BashTool.descriptionFor(shell)`), which every integration uses unless you pass your own, names the sites (the first
20) and methods in place of "network access is not available".

## Recordings

A shell with web access records every request and its response (status, headers and the body as a
blob, after credentials are scrubbed) with the call, and the policy without its credentials in the header. A shell
built from the recording (`CreateShell`, `ShellAtAsync`, `ReplayAsync`, the viewer) serves those responses in order
and never touches the network; a request that was not recorded fails with `Topwater replay: GET URL is not in the
recording`, which shows up as a difference.
The format is in [spec/topwater-file](../spec/topwater-file/README.md#web-exchanges).

Expected difference: a recording made before `curl` and `wget` existed (0.1.0-preview.2 and earlier), where the agent
tried one, recorded `command not found` (127). It now replays as an offline machine answers, `Could not resolve host`
(curl 6, wget 4), and shows up as a difference on those calls. Re-record, or accept them.

## In the browser

The TypeScript build in a browser uses `fetch` under the same policy, with two limits: the browser resolves
names itself, so internal addresses can be refused only when written as IP literals, and a site must allow the page's
origin with CORS, or the request fails like a broken connection. Without `-L`, a redirect cannot be seen
(`fetch` hides it) and fails the same way.

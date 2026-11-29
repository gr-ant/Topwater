// Copyright (c) Grant Miller. Licensed under the MIT License.

// Effect approvals: the host says yes or no to an outgoing write while the call waits. See docs/web.md.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Says what kind of effect an <see cref="EffectRequest"/> asks to make.
/// </summary>
[Experimental("TW005")]
public enum EffectKind
{
    /// <summary>
    /// An HTTP request from <c>curl</c> or <c>wget</c>, under <see cref="WebPolicy.ApprovalMethods"/>.
    /// </summary>
    Web,

    /// <summary>
    /// An HTTP request from a <see cref="ApiCommandExtensions.RegisterApi"/> program, under <see cref="ApiEndpoint.ApprovalMethods"/>.
    /// </summary>
    Api,

    /// <summary>
    /// A call to a tool marked with <see cref="ToolSpec.RequiresApproval"/>, such as a destructive MCP tool.
    /// </summary>
    Tool,
}

/// <summary>
/// Describes one effect the agent's command is about to make, exactly as it will be sent, for the host to approve or refuse.
/// </summary>
/// <remarks>
/// Nothing is sent while the approver runs. The request never holds a credential that the host adds (web policy credentials,
/// <see cref="ApiEndpoint.Auth"/>): those are added after a yes.
/// </remarks>
/// <param name="Kind">What kind of effect this is.</param>
/// <param name="Program">The command that makes it: <c>curl</c>, <c>wget</c>, or the name of the API or tool program.</param>
/// <param name="Method">The HTTP method, or <c>call</c> for a tool.</param>
/// <param name="Target">The full URL exactly as it will be sent (dot segments resolved), or the tool's name.</param>
/// <param name="BodyPreview">
/// The start of the request body (a tool's arguments as JSON), as UTF-8 made safe to show, at most 4096 characters; empty
/// when there is no body. Control, formatting, bidirectional, non-ASCII space and combining characters become
/// <c>\u{hex}</c>, and a run of more than 8 spaces becomes <c>\u{20}*N</c>. <see cref="BodyTruncated"/> says when it does
/// not show the whole body.
/// </param>
/// <param name="BodyDigest">The SHA-256 of the whole body in lowercase hex, which covers what the preview leaves out.</param>
/// <param name="CommandLine">The command that asked, shell-quoted and made safe to show as the preview is, at most 4096 characters.</param>
[Experimental("TW005")]
public sealed record EffectRequest(EffectKind Kind, string Program, string Method, string Target, string BodyPreview, string BodyDigest, string CommandLine)
{
    /// <summary>
    /// Gets why the request is asked about because of labels (<see cref="LabelViolationAction.Ask"/>): the data it would carry
    /// is more private or less trusted than the target accepts. It is <see langword="null"/> when only the method needs
    /// approval.
    /// </summary>
    [Experimental("TW006")]
    public string? LabelReason { get; init; }

    /// <summary>
    /// Gets the request headers that will be sent, one <c>Name: value</c> per line, each made safe to show as the body
    /// preview is; empty when there are none (always for a tool). A credential the host adds is never among them.
    /// </summary>
    /// <remarks>
    /// Headers can change what a request does (<c>X-HTTP-Method-Override</c>, <c>Content-Type</c>), so read them with the
    /// method. Every header counts: two requests that differ only in a header are different requests.
    /// </remarks>
    public string Headers { get; init; } = "";

    /// <summary>
    /// Gets the length of the whole request body in bytes.
    /// </summary>
    public long BodyLength { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="BodyPreview"/> leaves part of the body out; <see cref="BodyDigest"/> and
    /// <see cref="BodyLength"/> still cover all of it.
    /// </summary>
    public bool BodyTruncated { get; init; }

    /// <summary>
    /// Gets the SHA-256 of every header as sent, which the approval key uses whatever <see cref="Headers"/> shows.
    /// </summary>
    internal string HeadersDigest { get; init; } = "";
}

/// <summary>
/// Represents the host's answer to an <see cref="EffectRequest"/>.
/// </summary>
/// <param name="Approved">Whether the effect may go ahead.</param>
/// <param name="Reason">Why it was refused, which the agent is shown; or <see langword="null"/>.</param>
[Experimental("TW005")]
public sealed record EffectDecision(bool Approved, string? Reason = null);

/// <summary>
/// Decides whether the agent may make one effect. The call waits for the answer.
/// </summary>
/// <remarks>
/// The call's time limit is paused while this runs, and <see cref="ShellOptions.MaxApprovalWait"/> bounds it instead. An
/// approver that throws, runs past that limit or returns <see langword="null"/> refuses.
/// </remarks>
/// <param name="request">What will be sent.</param>
/// <param name="cancellationToken">A token that is cancelled when the call is cancelled or the wait runs out.</param>
/// <returns>The decision.</returns>
[Experimental("TW005")]
public delegate ValueTask<EffectDecision> EffectApprover(EffectRequest request, CancellationToken cancellationToken);

/// <summary>
/// One command's view of its web requests: who asks, and which requests it already had approved, so that
/// <c>curl --retry</c> of the same request does not ask again.
/// </summary>
internal sealed class EffectScope(string program, CommandContext context)
{
    public string Program { get; } = program;
    public CommandContext Context { get; } = context;
    public HashSet<string> Approved { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// One shell's approvals: asks the host's approver, pausing the call's time limit, and remembers refusals for the rest of
/// the call so a loop cannot ask again.
/// </summary>
internal sealed class EffectGate(Shell shell)
{
    public const int MaxPreviewChars = 4096;
    private const int MaxReasonChars = 500;
    private const string Final = ". The decision is final: do not retry it or work around it.";

    private readonly Dictionary<string, string?> _refused = new(StringComparer.Ordinal);

    /// <summary>
    /// Starts a new tool call: refusals from the last one are forgotten.
    /// </summary>
    public void BeginCall()
    {
        lock (this._refused)
        {
            this._refused.Clear();
        }
    }

    /// <summary>
    /// Saves the running call's refusals for a call run inside it, which <see cref="RestoreCall"/> puts back.
    /// </summary>
    public Dictionary<string, string?> SaveCall()
    {
        lock (this._refused)
        {
            return new(this._refused, StringComparer.Ordinal);
        }
    }

    public void RestoreCall(Dictionary<string, string?> saved)
    {
        lock (this._refused)
        {
            this._refused.Clear();
            foreach (var (key, reason) in saved)
            {
                this._refused[key] = reason;
            }
        }
    }

    public static string Key(EffectRequest r) => string.Join('\n', r.Kind, r.Program, r.Method, r.Target, r.BodyDigest, r.HeadersDigest);

    /// <summary>
    /// Returns whether this exact effect was refused earlier in the call, and why.
    /// </summary>
    public bool WasRefused(string key, out string? reason)
    {
        lock (this._refused)
        {
            return this._refused.TryGetValue(key, out reason);
        }
    }

    /// <summary>
    /// Notes in the audit trail that the agent tried an effect refused earlier in the call, which is refused again unasked.
    /// </summary>
    public void NoteRepeat(EffectRequest request, string? reason) => shell.AuditTrail?.NoteEffect(request, new(false, reason), repeat: true);

    public void Refuse(string key, string? reason)
    {
        lock (this._refused)
        {
            this._refused[key] = reason;
        }
    }

    /// <summary>
    /// Asks the approver, unless this effect was already refused in this call. With no approver the answer is no.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled during the wait.</exception>
    public async ValueTask<EffectDecision> AskAsync(EffectRequest request, CancellationToken cancellationToken)
    {
        var key = Key(request);
        if (this.WasRefused(key, out var earlier))
        {
            this.NoteRepeat(request, earlier);
            return new(false, earlier);
        }

        EffectDecision? decision = null;
        if (shell.Options.EffectApprover is { } approver)
        {
            var resume = shell.PauseCallBudget();
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (shell.Options.MaxApprovalWait < TimeSpan.FromDays(365))
                {
                    wait.CancelAfter(shell.Options.MaxApprovalWait);
                }

                // WaitAsync: an approver that ignores its token still loses at the limit, and its late yes counts for nothing.
                decision = await approver(request, wait.Token).AsTask().WaitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                decision = null; // An approver that fails or runs out of time approves nothing.
            }
            finally
            {
                resume();
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (decision is not { Approved: true })
        {
            decision = new(false, Clean(decision?.Reason));
            this.Refuse(key, decision.Reason);
        }

        shell.AuditTrail?.NoteEffect(request, decision, repeat: false);
        return decision;
    }

    /// <summary>
    /// Builds a request: the preview and digest of <paramref name="body"/>, the <paramref name="headers"/> as they will be
    /// sent, and the quoted command line, all made safe to show.
    /// </summary>
    public static EffectRequest Request(EffectKind kind, string program, string method, string target, byte[]? body, CommandContext? ctx,
        IEnumerable<KeyValuePair<string, string>>? headers = null)
    {
        body ??= [];
        var lines = (headers ?? []).Select(h => $"{h.Key}: {h.Value}").ToList();
        string preview = "";
        bool cut = false;
        if (body.Length > 0)
        {
            int take = Math.Min(body.Length, MaxPreviewChars * 4);
            preview = Show(Encoding.UTF8.GetString(body, 0, take), MaxPreviewChars, out cut);
            cut |= take < body.Length;
        }

        return new(kind, program, method, target, preview, Hex(body),
            ctx is null ? program : Show(string.Join(' ', ctx.Args.Prepend(ctx.Name).Select(Printf.ShellQuote)), MaxPreviewChars))
        {
            Headers = string.Join('\n', lines.Select(l => Show(l, MaxPreviewChars))),
            HeadersDigest = Hex(Encoding.UTF8.GetBytes(string.Join('\n', lines))),
            BodyLength = body.Length,
            BodyTruncated = cut,
        };
    }

    private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>
    /// Returns " (reason)" for a refusal message, or "" when no reason was given.
    /// </summary>
    public static string Why(string? reason) => string.IsNullOrEmpty(reason) ? "" : $" ({reason})";

    /// <summary>
    /// The wording for a refusal outside curl and wget: the model is told not to rephrase the call and ask again.
    /// </summary>
    public static string Refused(string what, string? reason) => $"{what} was refused{Why(reason)}{Final}";

    private static string? Clean(string? reason) => string.IsNullOrWhiteSpace(reason) ? null : Show(reason.Trim(), MaxReasonChars);

    /// <summary>
    /// Makes text safe to show: control characters (C0 and C1), formatting characters (bidirectional overrides and
    /// isolates), line and paragraph separators, non-ASCII spaces and combining marks become escapes, a run of more than
    /// <see cref="MaxSpaceRun"/> spaces becomes <c>\u{20}*N</c>, and the result is cut at <paramref name="max"/> characters.
    /// </summary>
    internal static string Show(string text, int max) => Show(text, max, out _);

    private const int MaxSpaceRun = 8;

    internal static string Show(string text, int max, out bool cut)
    {
        var shown = new StringBuilder();
        cut = false;
        for (int i = 0; i < text.Length;)
        {
            string piece;
            int used;
            int run = 0;
            while (i + run < text.Length && text[i + run] == ' ')
            {
                run++;
            }

            if (run > MaxSpaceRun)
            {
                (piece, used) = ($"\\u{{20}}*{run}", run);
            }
            else
            {
                Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out used); // A lone surrogate reads as U+FFFD.
                var category = Rune.GetUnicodeCategory(rune);
                bool escape = category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark
                    || category == UnicodeCategory.SpaceSeparator && rune.Value != ' ';
                piece = escape ? $"\\u{{{rune.Value:x}}}" : rune.ToString();
            }

            if (shown.Length + piece.Length > max)
            {
                cut = true;
                break;
            }

            shown.Append(piece);
            i += used;
        }

        return shown.ToString();
    }
}

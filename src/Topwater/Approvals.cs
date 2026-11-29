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
/// <param name="Target">The full URL, or the tool's name.</param>
/// <param name="BodyPreview">
/// The start of the request body (a tool's arguments as JSON), as UTF-8 with control and formatting characters escaped, at
/// most 4096 characters; empty when there is no body.
/// </param>
/// <param name="BodyDigest">The SHA-256 of the whole body in lowercase hex, which covers what the preview leaves out.</param>
/// <param name="CommandLine">The command that asked, shell-quoted, at most 4096 characters.</param>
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

    public static string Key(EffectRequest r) => string.Join('\n', r.Kind, r.Program, r.Method, r.Target, r.BodyDigest);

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

                decision = await approver(request, wait.Token).ConfigureAwait(false);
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

        return decision;
    }

    /// <summary>
    /// Builds a request: the preview and digest of <paramref name="body"/> and the quoted command line.
    /// </summary>
    public static EffectRequest Request(EffectKind kind, string program, string method, string target, byte[]? body, CommandContext? ctx) =>
        new(kind, program, method, target, Preview(body), Convert.ToHexString(SHA256.HashData(body ?? [])).ToLowerInvariant(),
            ctx is null ? program : Cut(string.Join(' ', ctx.Args.Prepend(ctx.Name).Select(Printf.ShellQuote))));

    /// <summary>
    /// Returns " (reason)" for a refusal message, or "" when no reason was given.
    /// </summary>
    public static string Why(string? reason) => string.IsNullOrEmpty(reason) ? "" : $" ({reason})";

    /// <summary>
    /// The wording for a refusal outside curl and wget: the model is told not to rephrase the call and ask again.
    /// </summary>
    public static string Refused(string what, string? reason) => $"{what} was refused{Why(reason)}{Final}";

    private static string? Clean(string? reason) => string.IsNullOrWhiteSpace(reason) ? null : Show(reason.Trim(), MaxReasonChars);

    private static string Preview(byte[]? body) => body is null or { Length: 0 } ? "" : Show(Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, MaxPreviewChars * 4)), MaxPreviewChars);

    private static string Cut(string s) => s.Length <= MaxPreviewChars ? s : s[..MaxPreviewChars];

    /// <summary>
    /// Makes text safe to show: control and formatting characters (new lines, bidirectional overrides) become escapes, and
    /// the result is cut at <paramref name="max"/> characters.
    /// </summary>
    internal static string Show(string text, int max)
    {
        var shown = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            var piece = category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                ? $"\\u{{{rune.Value:x}}}" : rune.ToString();
            if (shown.Length + piece.Length > max)
            {
                break;
            }

            shown.Append(piece);
        }

        return shown.ToString();
    }
}

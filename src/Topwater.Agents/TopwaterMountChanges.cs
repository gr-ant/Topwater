// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Topwater.Agents;

/// <summary>
/// Lets the agent ask its user to apply a staged mount's pending changes (<see cref="Shell.PendingChanges"/>) through Agent
/// Framework's tool approval, and applies exactly the changes the user was shown.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AsAIFunction"/> gives the model one function, <c>apply_mount_changes(mount)</c>, that always requires approval.
/// When the model calls it, the agent run ends with a <see cref="ToolApprovalRequestContent"/>, as for any
/// <see cref="ApprovalRequiredAIFunction"/>. Before asking the user, pass that request to <see cref="ReviewAsync"/>: it returns
/// the changes and a bounded text to show. Answer with <c>request.CreateResponse(approved, reason)</c> in the next run.
/// </para>
/// <para>
/// <see cref="ReviewAsync"/> records a digest of every change it returned, contents included. On approval the function compares
/// the mount's pending changes with that digest, holding the shell's call lock, and applies them only if they are the same,
/// through <see cref="Shell.ApplyChangesAsync"/>. If anything changed after the review (the agent, another agent on the same
/// shell, a refresh), or the request was never reviewed, nothing is applied and the model is told to ask again. A rejected
/// request leaves the changes pending.
/// </para>
/// <para>
/// The digests are kept in memory, in this object, for the most recent reviews. An approval that reaches another process, or
/// one approved by a "don't ask again" rule without a review, applies nothing.
/// </para>
/// </remarks>
[Experimental("TW003")]
public sealed class TopwaterMountChanges
{
    private const int MaxReviews = 100;
    private const int MaxShownChanges = 50;
    private const int MaxShownName = 200;

    private readonly Shell _shell;
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    // Call ID to the mount and digest that the user was shown; the oldest are dropped past MaxReviews.
    private readonly Dictionary<string, (string Mount, byte[] Digest)> _reviewed = new(StringComparer.Ordinal);
    private readonly Queue<string> _reviewOrder = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="TopwaterMountChanges"/> class.
    /// </summary>
    /// <param name="shell">The shell whose mounts the changes are in.</param>
    /// <exception cref="ArgumentNullException"><paramref name="shell"/> is <see langword="null"/>.</exception>
    public TopwaterMountChanges(Shell shell)
    {
        ArgumentNullException.ThrowIfNull(shell);

        this._shell = shell;
    }

    /// <summary>
    /// Gets the shell whose mounts the changes are in.
    /// </summary>
    public Shell Shell => this._shell;

    /// <summary>
    /// Builds the function the model calls to ask for a mount's pending changes to be applied. It always requires approval.
    /// </summary>
    /// <param name="name">The function name the model sees.</param>
    /// <param name="description">The function description the model sees.</param>
    /// <returns>An <see cref="ApprovalRequiredAIFunction"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    public AIFunction AsAIFunction(string name = "apply_mount_changes", string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        lock (this._names)
        {
            this._names.Add(name);
        }

        AIFunction function = AIFunctionFactory.Create(
            ([Description("The mount point, such as /mnt/notes.")] string mount, CancellationToken cancellationToken) =>
                this.ApplyAsync(name, mount, cancellationToken),
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = description ??
                    "Asks the user to apply your changes in a staged mounted folder to its source. The user sees every pending " +
                    "change in that folder (see `mount --changes DIR`) and approves or rejects them all. Call it once your " +
                    "changes there are complete. If the user rejects it, the changes stay pending; do not ask again unless the " +
                    "user tells you to.",
            });

        return new ApprovalRequiredAIFunction(function);
    }

    /// <summary>
    /// Gets the changes an approval request from <see cref="AsAIFunction"/> would apply, for the host to show its user, and
    /// records them as the ones the user saw.
    /// </summary>
    /// <param name="request">An approval request from an agent run.</param>
    /// <param name="cancellationToken">A token that cancels the wait for the shell's call lock.</param>
    /// <returns>
    /// The review, or <see langword="null"/> when the request is not for a function from <see cref="AsAIFunction"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public async Task<MountChangeReview?> ReviewAsync(ToolApprovalRequestContent request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ToolCall is not FunctionCallContent call || !this.IsMine(call.Name))
        {
            return null;
        }

        string mount = MountArgument(call.Arguments);
        return await this._shell.RunGatedAsync(() =>
        {
            if (this.Find(mount) is not { } info)
            {
                this.Forget(call.CallId);
                return Task.FromResult<MountChangeReview?>(new MountChangeReview(mount, [], $"There is no mount at {Show(mount)}; nothing would be applied."));
            }

            IReadOnlyList<MountChange> changes = this._shell.PendingChanges(info.Path);
            this.Remember(call.CallId, info.Path, Digest(changes));
            return Task.FromResult<MountChangeReview?>(new MountChangeReview(info.Path, changes, Describe(info, changes)));
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ApplyAsync(string name, string mount, CancellationToken cancellationToken)
    {
        string? callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;
        (string Mount, byte[] Digest) reviewed = default;
        bool known;
        lock (this._reviewed)
        {
            known = callId is not null && this._reviewed.Remove(callId, out reviewed);
        }

        if (!known)
        {
            return $"Nothing was applied: the user approved without being shown the changes. Call {name} again to ask.";
        }

        bool applied = false;
        return await this._shell.RunAuditedAsync(name, name + " " + mount, async () =>
        {
            if (this.Find(mount) is not { } info || info.Path != reviewed.Mount)
            {
                return $"Nothing was applied: {Show(mount)} is not the mount the user was shown.";
            }

            IReadOnlyList<MountChange> changes = this._shell.PendingChanges(info.Path);
            if (!CryptographicOperations.FixedTimeEquals(Digest(changes), reviewed.Digest))
            {
                return $"Nothing was applied: the changes in {info.Path} changed after the user was shown them. They are still pending. Call {name} again to ask about them as they are now.";
            }

            if (changes.Count == 0)
            {
                applied = true;
                return $"There were no pending changes in {info.Path}.";
            }

            MountApplyResult result = await this._shell.ApplyChangesAsync(info.Path, changes, cancellationToken).ConfigureAwait(false);
            if (result.Failed is null)
            {
                applied = true;
                return $"The user approved, and all {changes.Count} changes in {info.Path} were applied.";
            }

            // The source's error text is for the host only (MountApplyResult.Error), so the model gets the kind of failure.
            return $"The user approved, but applying stopped at {result.Failed.KindName} {Show(result.Failed.Path)}: " +
                (result.Conflict ? "the source changed since it was read" : "the source failed") +
                $". {result.Applied.Count} of {changes.Count} changes were applied; the rest are still pending.";
        },
        cancellationToken,
        exitOf: _ => applied ? 0 : 1, // Anything short of applying every change is a failure in the record.
        whenRefused: () => $"Nothing was applied: the host's audit log is unavailable, so the changes are still pending. Calling {name} again will not help until the host fixes it.").ConfigureAwait(false);
    }

    private bool IsMine(string name)
    {
        lock (this._names)
        {
            return this._names.Contains(name);
        }
    }

    private MountInfo? Find(string mount)
    {
        string path = "/" + string.Join('/', mount.Split('/', StringSplitOptions.RemoveEmptyEntries));
        return this._shell.Mounts.FirstOrDefault(m => m.Path == path);
    }

    private void Remember(string callId, string mount, byte[] digest)
    {
        lock (this._reviewed)
        {
            if (!this._reviewed.ContainsKey(callId))
            {
                this._reviewOrder.Enqueue(callId);
            }

            this._reviewed[callId] = (mount, digest);
            while (this._reviewOrder.Count > MaxReviews)
            {
                this._reviewed.Remove(this._reviewOrder.Dequeue());
            }
        }
    }

    private void Forget(string callId)
    {
        lock (this._reviewed)
        {
            this._reviewed.Remove(callId);
        }
    }

    private static string MountArgument(IDictionary<string, object?>? arguments) =>
        arguments?.TryGetValue("mount", out object? value) == true
            ? value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()!,
                _ => value?.ToString() ?? string.Empty,
            }
            : string.Empty;

    /// <summary>
    /// Hashes every field that <see cref="Shell.ApplyChangesAsync"/> matches on, each one length-prefixed so no two sets
    /// share a digest by concatenation.
    /// </summary>
    private static byte[] Digest(IReadOnlyList<MountChange> changes)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] number = new byte[8];

        void Add(ReadOnlySpan<byte> bytes, bool present = true)
        {
            BitConverter.TryWriteBytes(number, present ? bytes.Length : -1L);
            hash.AppendData(number);
            hash.AppendData(bytes);
        }

        void AddText(string? text) => Add(text is null ? [] : Encoding.UTF8.GetBytes(text), text is not null);

        Add(BitConverter.GetBytes(changes.Count));
        foreach (MountChange c in changes)
        {
            AddText(c.KindName);
            AddText(c.Path);
            AddText(c.To);
            AddText(c.Version);
            Add(c.Content, c.Content is not null);
        }

        return hash.GetHashAndReset();
    }

    private static string Describe(MountInfo info, IReadOnlyList<MountChange> changes)
    {
        if (changes.Count == 0)
        {
            return $"No pending changes in {Show(info.Path)} ({Show(info.Type)} {Show(info.Id)}).";
        }

        long bytes = changes.Sum(c => (long)(c.Content?.Length ?? 0));
        StringBuilder text = new();
        text.Append(CultureInfo.InvariantCulture, $"Apply {changes.Count} change{(changes.Count == 1 ? "" : "s")} to {Show(info.Type)} {Show(info.Id)} (mounted at {Show(info.Path)}), {bytes:N0} bytes written:\n");
        foreach (MountChange c in changes.Take(MaxShownChanges))
        {
            text.Append(CultureInfo.InvariantCulture, $"  {c.KindName} {Show(c.Path)}");
            if (c.To is not null)
            {
                text.Append(" -> ").Append(Show(c.To));
            }

            if (c.Content is not null)
            {
                text.Append(CultureInfo.InvariantCulture, $" ({c.Content.Length:N0} bytes{(c.Version is null ? ", new" : "")})");
            }

            if (c.Note is not null)
            {
                text.Append(" - ").Append(Show(c.Note));
            }

            text.Append('\n');
        }

        if (changes.Count > MaxShownChanges)
        {
            text.Append(CultureInfo.InvariantCulture, $"  ... and {changes.Count - MaxShownChanges} more\n");
        }

        return text.ToString();
    }

    /// <summary>
    /// Makes a name safe to show on one line: control and formatting characters (new lines, bidirectional overrides) become
    /// escapes, and a long name is cut.
    /// </summary>
    private static string Show(string text)
    {
        StringBuilder shown = new();
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (shown.Length >= MaxShownName)
            {
                return shown.Append("...").ToString();
            }

            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                shown.Append(CultureInfo.InvariantCulture, $"\\u{{{rune.Value:x}}}");
            }
            else
            {
                shown.Append(rune.ToString());
            }
        }

        return shown.ToString();
    }
}

/// <summary>
/// Represents the changes an approval request from <see cref="TopwaterMountChanges"/> would apply, as the host shows them to
/// its user.
/// </summary>
/// <param name="Mount">The mount point.</param>
/// <param name="Changes">
/// Every change that approval applies, in order, contents included, with the source's <see cref="MountChange.Note"/>.
/// </param>
/// <param name="Text">
/// A summary to show the user: the source, the number of changes and bytes, and one line for each of the first 50 changes.
/// Names are on one line each, with control and formatting characters escaped and long names cut.
/// </param>
[Experimental("TW003")]
public sealed record MountChangeReview(string Mount, IReadOnlyList<MountChange> Changes, string Text);

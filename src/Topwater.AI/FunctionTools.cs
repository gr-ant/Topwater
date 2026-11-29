// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Topwater.AI;

/// <summary>
/// Decides whether the agent may make one call to a function that requires approval (an <see cref="ApprovalRequiredAIFunction"/>).
/// </summary>
/// <remarks>
/// Answer with <c>request.CreateResponse(approved, reason)</c>. These are the same request and response that the
/// function-invoking chat client in Microsoft.Extensions.AI passes to the user.
/// </remarks>
/// <param name="request">
/// The call waiting for approval. Its <c>ToolCall</c> is a <see cref="FunctionCallContent"/> that carries the function's name
/// and arguments.
/// </param>
/// <param name="cancellationToken">A token that is cancelled when the call is cancelled or runs out of time.</param>
/// <returns>The response that approves or refuses the call.</returns>
public delegate ValueTask<ToolApprovalResponseContent> ToolApprover(ToolApprovalRequestContent request, CancellationToken cancellationToken);

/// <summary>
/// Gives the agent Microsoft.Extensions.AI functions as commands.
/// </summary>
public static partial class AIExtensions
{
    /// <summary>
    /// Exposes Microsoft.Extensions.AI functions as one program with a subcommand for each function.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This works the way <see cref="ToolCommandExtensions.RegisterTools(Shell, string, IEnumerable{ToolSpec}, ToolInvoker, string?)"/>
    /// does for any tool described by a schema: <c>program</c> lists the functions, <c>program FUNCTION --help</c> documents one
    /// from its description and JSON schema, and <c>program FUNCTION --arg value</c> (or <c>--json '{...}'</c>) calls it.
    /// </para>
    /// <para>
    /// A function that requires approval (an <see cref="ApprovalRequiredAIFunction"/>) is called only after
    /// <paramref name="approver"/> approves that call. Without an approver, registering such a function fails.
    /// </para>
    /// <para>
    /// An exception that a function throws becomes a failed command. Its message is shown only for an
    /// <see cref="ArgumentException"/>.
    /// </para>
    /// </remarks>
    /// <param name="shell">The shell to register the program in.</param>
    /// <param name="program">The program's name.</param>
    /// <param name="functions">The functions, each called by its <see cref="AITool.Name"/>.</param>
    /// <param name="approver">The approver asked before each call to a function that requires approval.</param>
    /// <param name="description">The description shown in <c>help</c> and at the top of <c>program --help</c>.</param>
    /// <returns>The same shell, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// Two functions share a name, or a function requires approval and <paramref name="approver"/> is <see langword="null"/>.
    /// </exception>
    public static Shell RegisterTools(this Shell shell, string program, IEnumerable<AIFunction> functions, ToolApprover? approver = null, string? description = null)
    {
        var byName = new Dictionary<string, AIFunction>(StringComparer.Ordinal);
        foreach (var function in functions)
        {
            if (!byName.TryAdd(function.Name, function))
            {
                throw new ArgumentException($"Two functions are named '{function.Name}'.", nameof(functions));
            }
        }

        var needApproval = byName.Values.Where(f => f.GetService<ApprovalRequiredAIFunction>() is not null).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        if (needApproval.Count > 0 && approver is null)
        {
            throw new ArgumentException($"These functions require approval but no approver was given: {string.Join(", ", needApproval.Order(StringComparer.Ordinal))}.", nameof(approver));
        }

        var specs = byName.Values.Select(f => new ToolSpec(f.Name, f.Description, f.JsonSchema));
        return shell.RegisterTools(program, specs, (name, args, token) => InvokeAsync(program, byName[name], needApproval.Contains(name) ? approver : null, args, token), description);
    }

    /// <summary>
    /// Adapts <paramref name="approver"/> to answer the shell's effect approvals (<see cref="ShellOptions.EffectApprover"/>), for
    /// hosts that already answer Microsoft.Extensions.AI approval requests in process.
    /// </summary>
    /// <remarks>
    /// Each effect becomes a <see cref="ToolApprovalRequestContent"/> whose <see cref="FunctionCallContent"/> is named after the
    /// tool (for a tool call) or the program (for a web or API request), with the arguments <c>kind</c>, <c>program</c>,
    /// <c>method</c>, <c>target</c>, <c>headers</c>, <c>bodyPreview</c>, <c>bodyLength</c>, <c>bodyTruncated</c>,
    /// <c>bodyDigest</c>, <c>commandLine</c> and <c>labelReason</c> (why labels ask, or <see langword="null"/>). The response's
    /// <c>Approved</c> and <c>Reason</c> become the decision. The approver is awaited inside the running bash call, so it must
    /// answer without ending the chat turn.
    /// </remarks>
    /// <param name="approver">The approver to ask.</param>
    /// <returns>An effect approver that asks <paramref name="approver"/>.</returns>
    [Experimental("TW005")]
    public static EffectApprover AsEffectApprover(this ToolApprover approver)
    {
        ArgumentNullException.ThrowIfNull(approver);
        return async (request, cancellationToken) =>
        {
            var arguments = new Dictionary<string, object?>
            {
                ["kind"] = request.Kind.ToString(), ["program"] = request.Program, ["method"] = request.Method, ["target"] = request.Target,
                ["headers"] = request.Headers, ["bodyPreview"] = request.BodyPreview, ["bodyLength"] = request.BodyLength, ["bodyTruncated"] = request.BodyTruncated,
                ["bodyDigest"] = request.BodyDigest, ["commandLine"] = request.CommandLine, ["labelReason"] = request.LabelReason,
            };
            var call = new FunctionCallContent("call_" + Guid.NewGuid().ToString("N"), request.Kind == EffectKind.Tool ? request.Target : request.Program, arguments);
            var response = await approver(new ToolApprovalRequestContent(Guid.NewGuid().ToString("N"), call), cancellationToken).ConfigureAwait(false);
            return new EffectDecision(response is { Approved: true }, response?.Reason);
        };
    }

    private static async Task<ToolResult> InvokeAsync(string program, AIFunction function, ToolApprover? approver, JsonObject args, CancellationToken token)
    {
        var arguments = args.ToDictionary(kv => kv.Key, kv => (object?)JsonSerializer.SerializeToElement(kv.Value));
        string prefix = $"{program} {function.Name}: ";
        try
        {
            if (approver is not null)
            {
                var call = new FunctionCallContent("call_" + Guid.NewGuid().ToString("N"), function.Name, arguments);
                ToolApprovalResponseContent? response;
                try { response = await approver(new ToolApprovalRequestContent(Guid.NewGuid().ToString("N"), call), token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested) { response = null; }   // An approver that fails approves nothing.

                if (response is not { Approved: true })
                {
                    // The wording makes the model take no for an answer instead of rephrasing the call and asking again.
                    var reason = string.IsNullOrWhiteSpace(response?.Reason) ? "" : $" ({response!.Reason!.Trim()})";
                    return new ToolResult($"{prefix}the user refused this call{reason}. The decision is final: do not retry it or work around it.", IsError: true);
                }
            }

            var result = await function.InvokeAsync(new AIFunctionArguments(arguments), token).ConfigureAwait(false);
            return new ToolResult(result switch
            {
                null => "",
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()!,
                JsonElement e => e.GetRawText(),
                _ => JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions),
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException e)
        {
            return new ToolResult(prefix + e.Message, IsError: true);
        }
        catch (Exception e)
        {
            // As in FunctionInvokingChatClient's default, the host's exception details stay out of the model's context.
            return new ToolResult($"{prefix}the function failed ({e.GetType().Name})", IsError: true);
        }
    }
}

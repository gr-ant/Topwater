// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Topwater.AI;

/// <summary>
/// Decides whether the agent may make one call to a function that requires approval (an <see cref="ApprovalRequiredAIFunction"/>).
/// Answer with <c>request.CreateResponse(approved, reason)</c>, the same request and response Microsoft.Extensions.AI's
/// function-invoking chat client passes to the user.
/// </summary>
/// <param name="request">The call waiting for approval: <c>request.ToolCall</c> is a <see cref="FunctionCallContent"/> with the function's name and arguments.</param>
/// <param name="cancellationToken">Cancelled when the call is cancelled or runs out of time.</param>
public delegate ValueTask<ToolApprovalResponseContent> ToolApprover(ToolApprovalRequestContent request, CancellationToken cancellationToken);

/// <summary>Gives the agent Microsoft.Extensions.AI functions as commands.</summary>
public static partial class AIExtensions
{
    /// <summary>
    /// Exposes Microsoft.Extensions.AI functions as one program with a subcommand per function, the way
    /// <see cref="ToolCommandExtensions.RegisterTools(Shell, string, IEnumerable{ToolSpec}, ToolInvoker, string?)"/> does for any
    /// schema-described tool: <c>program</c> lists them, <c>program FUNCTION --help</c> documents one from its description and
    /// JSON schema, and <c>program FUNCTION --arg value</c> (or <c>--json '{...}'</c>) calls it.
    /// A function that requires approval (an <see cref="ApprovalRequiredAIFunction"/>) is called only after <paramref name="approver"/>
    /// approves that call; without an approver such a function is refused here, with an <see cref="ArgumentException"/>.
    /// An exception the function throws becomes a failed command; its message is shown only for an <see cref="ArgumentException"/>.
    /// </summary>
    /// <param name="shell">The shell to register the program in.</param>
    /// <param name="program">The program's name.</param>
    /// <param name="functions">The functions, each called by its <see cref="AITool.Name"/>.</param>
    /// <param name="approver">Asked before each call to a function that requires approval.</param>
    /// <param name="description">Shown in <c>help</c> and at the top of <c>program --help</c>.</param>
    /// <returns>The shell.</returns>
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
                catch (Exception) when (!token.IsCancellationRequested) { response = null; }   // an approver that fails approves nothing

                if (response is not { Approved: true })
                {
                    // worded so the model takes no for an answer instead of rephrasing the call and asking again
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
            // like FunctionInvokingChatClient's default: the host's exception details stay out of the model's context
            return new ToolResult($"{prefix}the function failed ({e.GetType().Name})", IsError: true);
        }
    }
}

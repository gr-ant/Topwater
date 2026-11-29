// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Topwater.Mcp;

/// <summary>
/// Represents the options for <see cref="McpExtensions.MountMcpAsync(Shell, string, McpClient, McpMountOptions?, CancellationToken)"/>.
/// </summary>
public sealed class McpMountOptions
{
    /// <summary>
    /// Gets the description shown in <c>help</c> and at the top of <c>program --help</c>.
    /// </summary>
    /// <remarks>
    /// When this is <see langword="null"/>, the server's own description is used.
    /// </remarks>
    public string? Description { get; init; }
    /// <summary>
    /// Gets a filter that receives each tool's MCP name and returns <see langword="false"/> to hide that tool from the agent,
    /// for example to expose only read-only tools.
    /// </summary>
    public Func<string, bool>? Include { get; init; }
    /// <summary>
    /// Gets a function that receives each tool's MCP name and returns whether every call to it waits for
    /// <see cref="ShellOptions.EffectApprover"/> (<see cref="ToolSpec.RequiresApproval"/>).
    /// </summary>
    /// <remarks>
    /// When this is <see langword="null"/> (the default), a tool needs approval unless the server marks it
    /// <c>readOnlyHint: true</c> or <c>destructiveHint: false</c>. That follows the MCP specification, where a tool without
    /// annotations may be destructive. Mounting such a tool in a shell without an approver fails, so return
    /// <see langword="false"/> here to mount it without approvals.
    /// </remarks>
    [Experimental("TW005")]
    public Func<string, bool>? RequiresApproval { get; init; }
}

/// <summary>
/// Represents an MCP server mounted as a command.
/// </summary>
/// <remarks>
/// Dispose it to close a connection that the mount opened itself.
/// </remarks>
public sealed class McpMount : IAsyncDisposable
{
    private readonly bool _ownsClient;

    internal McpMount(McpClient client, IReadOnlyList<string> tools, bool ownsClient)
    {
        this.Client = client; this.Tools = tools; this._ownsClient = ownsClient;
    }

    /// <summary>
    /// Gets the MCP client the tools are called through.
    /// </summary>
    public McpClient Client { get; }
    /// <summary>
    /// Gets the MCP names of the tools exposed to the agent.
    /// </summary>
    public IReadOnlyList<string> Tools { get; }

    /// <summary>
    /// Disposes <see cref="Client"/> when the mount started it; otherwise does nothing.
    /// </summary>
    /// <returns>A task that completes when the client has been disposed.</returns>
    public ValueTask DisposeAsync() => this._ownsClient ? this.Client.DisposeAsync() : ValueTask.CompletedTask;
}

/// <summary>
/// Provides extension methods that mount MCP servers in a shell as programs.
/// </summary>
public static class McpExtensions
{
    /// <summary>
    /// Mounts a connected MCP server as one program: <c>program</c> lists its tools, <c>program TOOL --help</c>
    /// documents one, and <c>program TOOL --arg value</c> calls it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The model sees no tool definitions up front. It discovers them the way it would discover any command-line program.
    /// </para>
    /// <para>
    /// The tool list is read once, when mounting. The calls are real: they reach the server.
    /// </para>
    /// </remarks>
    /// <param name="shell">The shell to mount the server in.</param>
    /// <param name="program">The name of the program the tools appear under.</param>
    /// <param name="client">The connected MCP client. The mount does not take ownership of it.</param>
    /// <param name="options">The options for the mount, or <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The mount, which lists the exposed tools.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ArgumentException">A tool needs approval and the shell has no <see cref="ShellOptions.EffectApprover"/>.</exception>
    public static Task<McpMount> MountMcpAsync(this Shell shell, string program, McpClient client, McpMountOptions? options = null, CancellationToken cancellationToken = default)
        => OffContext.Run(() => MountAsync(shell, program, client, options, ownsClient: false, cancellationToken));

    /// <summary>
    /// Starts a local MCP server over stdio and mounts it, for example
    /// <c>MountMcpAsync("fs", "npx", ["-y", "@modelcontextprotocol/server-filesystem", "/data"])</c>.
    /// </summary>
    /// <param name="shell">The shell to mount the server in.</param>
    /// <param name="program">The name of the program the tools appear under.</param>
    /// <param name="command">The host command that starts the server.</param>
    /// <param name="arguments">The arguments for <paramref name="command"/>, or <see langword="null"/> for none.</param>
    /// <param name="options">The options for the mount, or <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The mount, which owns the started server's client and closes it when disposed.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ArgumentException">A tool needs approval and the shell has no <see cref="ShellOptions.EffectApprover"/>.</exception>
    public static Task<McpMount> MountMcpAsync(this Shell shell, string program, string command, IEnumerable<string>? arguments = null, McpMountOptions? options = null, CancellationToken cancellationToken = default)
        => OffContext.Run(() => StartAndMountAsync(shell, program, command, arguments, options, cancellationToken));

    private static async Task<McpMount> StartAndMountAsync(Shell shell, string program, string command, IEnumerable<string>? arguments, McpMountOptions? options, CancellationToken cancellationToken)
    {
        var transport = new StdioClientTransport(new StdioClientTransportOptions { Name = program, Command = command, Arguments = arguments?.ToList() });
        var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken).ConfigureAwait(false);
        try { return await MountAsync(shell, program, client, options, ownsClient: true, cancellationToken).ConfigureAwait(false); }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static async Task<McpMount> MountAsync(Shell shell, string program, McpClient client, McpMountOptions? options, bool ownsClient, CancellationToken ct)
    {
        var tools = (await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false))
            .Where(t => options?.Include?.Invoke(t.Name) ?? true)
            .Select(t => new ToolSpec(t.Name, t.Description, t.JsonSchema)
            {
                // MCP: readOnlyHint defaults to false and destructiveHint to true, so an unannotated tool may be destructive.
                RequiresApproval = options?.RequiresApproval?.Invoke(t.Name)
                    ?? (t.ProtocolTool.Annotations?.ReadOnlyHint != true && t.ProtocolTool.Annotations?.DestructiveHint != false),
            }).ToList();
        var description = options?.Description ?? client.ServerInfo?.Description ?? client.ServerInfo?.Title ?? $"{client.ServerInfo?.Name ?? program} tools";

        shell.RegisterTools(program, tools, async (tool, args, token) =>
        {
            var arguments = args.ToDictionary(kv => kv.Key, kv => (object?)JsonDocument.Parse(kv.Value?.ToJsonString() ?? "null").RootElement.Clone());
            CallToolResult result;
            try { result = await client.CallToolAsync(tool, arguments, cancellationToken: token).ConfigureAwait(false); }
            catch (ModelContextProtocol.McpException e) { return new ToolResult(e.Message, IsError: true); }
            // A server that timed out or died is a failed command, not a reason to end the agent's run.
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new ToolResult("the server did not answer in time", IsError: true); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { return new ToolResult($"the server is not reachable: {e.Message}", IsError: true); }
            return new ToolResult(Render(result), result.IsError == true);
        }, description);
        return new McpMount(client, tools.Select(t => t.Name).ToList(), ownsClient);
    }

    private static string Render(CallToolResult result)
    {
        var parts = new List<string>();
        foreach (var block in result.Content ?? [])
        {
            parts.Add(block switch
            {
                TextContentBlock t => t.Text,
                EmbeddedResourceBlock { Resource: TextResourceContents r } => r.Text,
                ImageContentBlock i => $"[image, {i.MimeType}]",
                ResourceLinkBlock l => $"[resource {l.Uri}{(l.MimeType is { } mime ? ", " + mime : "")}]",
                EmbeddedResourceBlock { Resource: { } other } => $"[resource {other.Uri}{(other.MimeType is { } mime ? ", " + mime : "")}]",
                _ => $"[{block.Type} content]",
            });
        }

        if (parts.Count == 0 && result.StructuredContent is { } structured)
        {
            parts.Add(structured.ToString() ?? "");
        }

        return string.Join("\n", parts);
    }
}

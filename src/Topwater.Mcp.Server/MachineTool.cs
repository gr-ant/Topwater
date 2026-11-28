// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Topwater.Mcp.Server;

/// <summary>
/// The <c>bash</c> tool: <see cref="BashTool"/>'s name, schema and output, run on the caller's machine.
/// </summary>
internal sealed class MachineTool(TopwaterServerOptions options) : McpServerTool
{
    private static readonly JsonElement s_schema = JsonDocument.Parse(BashTool.InputSchemaJson).RootElement.Clone();

    /// <summary>
    /// The server description for the standalone server, whose machines have nothing from outside.
    /// </summary>
    internal const string PlainServerDescription =
        "A private simulated Linux machine with a `bash` tool for working with files and text; commands run in memory on the server and cannot reach its real files, processes or network.";

    /// <summary>
    /// The server description when the host sets machines up: the server cannot tell what they were given.
    /// </summary>
    internal const string ConfiguredServerDescription =
        "A private simulated Linux machine with a `bash` tool for working with files and text; commands run in memory on the server. " +
        "Programs, folders and web access this server's operator added act on real systems; `help` lists the programs.";

    private const string NoNetwork = "Python, network access and package installation are not. ";

    /// <summary>
    /// Gets the server description for <paramref name="options"/>.
    /// </summary>
    internal static string ServerDescription(TopwaterServerOptions options) =>
        options.ConfigureMachine is null ? PlainServerDescription : ConfiguredServerDescription;

    /// <summary>
    /// Gets the tool description for <paramref name="options"/>. With host setup it keeps the sentence about the host's
    /// programs and does not promise there is no network, since setup may have allowed some.
    /// </summary>
    internal static string ToolDescription(TopwaterServerOptions options) => options.ToolDescription ?? (options.ConfigureMachine is null
        ? BashTool.NoProgramsDescription
        : BashTool.Description.Replace(NoNetwork, "Python and package installation are not, and the network only where this server's operator allowed it. ", StringComparison.Ordinal));

    private readonly Tool _tool = new()
    {
        Name = BashTool.Name,
        Description = ToolDescription(options),
        InputSchema = s_schema,
    };

    public override Tool ProtocolTool => this._tool;

    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        if (request.Params?.Arguments is not { } arguments || !arguments.TryGetValue("command", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return Result("bash: the \"command\" argument (a string) is required\n[exit code 2]", true);
        }

        // The request guard checked the caller before the SDK read the body; this only reads who it was.
        var user = request.User ?? new ClaimsPrincipal(new ClaimsIdentity());
        if (RequestGuard.PrincipalOf(user, options.Authentication) is not { } principal)
        {
            return Result("server error: the caller is not known", true);
        }

        var registry = request.Services!.GetRequiredService<MachineRegistry>();
        var (text, isError) = await registry.CallAsync(principal, user, value.GetString()!, cancellationToken).ConfigureAwait(false);
        return Result(text, isError);
    }

    private static CallToolResult Result(string text, bool isError) => new() { Content = [new TextContentBlock { Text = text }], IsError = isError };
}

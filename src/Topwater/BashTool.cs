// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Provides the single tool definition to give the model. Wire its <c>command</c> input to <see cref="Shell.RunAsync"/>.
/// </summary>
public static class BashTool
{
    /// <summary>
    /// The tool's name, <c>bash</c>.
    /// </summary>
    public const string Name = "bash";

    /// <summary>
    /// The tool's description for the model.
    /// </summary>
    public const string Description =
        "Run a command in a sandboxed Linux shell (bash). The working directory, environment variables and files persist between calls. " +
        "Standard command-line tools are available (ls, cat, grep, sed, awk, jq, find, sort, diff, git, ...); git works on local repositories. " +
        "Python, network access and package installation are not. " +
        "Read Word, Excel, PowerPoint and HTML files with `to-markdown FILE`. " +
        "Other programs on this machine are live interfaces to this application's systems, so their actions are real: " +
        "run `help` to list them and `<program> --help` for usage.";

    /// <summary>
    /// Gets <see cref="Description"/> without its last sentence, which is about the app's own programs, for a server whose
    /// machines have none (<c>topwater mcp</c> and Topwater.Mcp.Server without host setup).
    /// </summary>
    internal static string NoProgramsDescription { get; } =
        Description[..Description.IndexOf("Other programs", StringComparison.Ordinal)] + "Run `help` to list the commands and `<command> --help` for usage.";

    private const string NoNetwork = "Python, network access and package installation are not. ";

    /// <summary>
    /// Gets the <see cref="Description"/> tailored to a shell.
    /// </summary>
    /// <remarks>
    /// When the shell has web access (<see cref="Shell.AllowWeb(WebPolicy)"/>), the text names the sites (the first 20) and methods
    /// that <c>curl</c> and <c>wget</c> can reach instead of saying there is no network. It also names each mounted folder.
    /// </remarks>
    /// <param name="shell">The shell the description is for.</param>
    /// <returns>The tool description for <paramref name="shell"/>.</returns>
    public static string DescriptionFor(Shell shell)
    {
        var text = Description;
        if (shell.Web is { IsReplay: false, Policy: var p } && !ReferenceEquals(p, WebSession.NoNetwork) && p.Domains.Count > 0)
        {
            var sites = string.Join(", ", p.Domains.Take(20).Select(d => d.Trim())) + (p.Domains.Count > 20 ? $", and {p.Domains.Count - 20} more" : "");
            var methods = string.Join(", ", p.Methods.Concat(p.ApprovalMethods).Select(m => m.ToUpperInvariant()).Distinct());
            if (p.ApprovalMethods.Count > 0)
            {
                methods += $"; {string.Join(", ", p.ApprovalMethods.Select(m => m.ToUpperInvariant()))} need the user's approval";
            }

            text = text.Replace(NoNetwork, $"Python and package installation are not; `curl` and `wget` reach only these sites (methods: {methods}): {sites}. ");
        }
        return text + MountSentences(shell);
    }

    /// <summary>
    /// Builds one sentence per mount (see docs/mounts.md), so the model knows the folders from outside are there.
    /// </summary>
    private static string MountSentences(Shell shell) => string.Concat(shell.Mounts.OrderBy(m => m.Path, StringComparer.Ordinal).Select(m => m.Mode switch
    {
        MountMode.ReadOnly => $" `{m.Path}` is a folder from outside, read-only.",
        MountMode.Staged => $" `{m.Path}` is a folder from outside; your changes there are reviewed before they are saved (`mount --changes`).",
        _ => $" `{m.Path}` is a folder from outside; your changes there are saved to it after each command.",
    }));

    /// <summary>
    /// The tool's input schema: one required string property, <c>command</c>.
    /// </summary>
    public const string InputSchemaJson = """
        {
          "type": "object",
          "properties": {
            "command": { "type": "string", "description": "The bash command to run." }
          },
          "required": ["command"]
        }
        """;

    /// <summary>
    /// Runs the model's command and returns the text to send back as the tool result.
    /// </summary>
    /// <remarks>
    /// Calls on one shell run one at a time, in the order they arrive, together with the calls that Topwater.AI and
    /// Topwater.Agents make on it. Calls made with <see cref="Shell.RunAsync"/> directly are not serialized.
    /// </remarks>
    /// <param name="shell">The shell that runs the command.</param>
    /// <param name="command">The command line the model asked to run.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The command's output, formatted as a tool result.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<string> ExecuteAsync(Shell shell, string command, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => shell.RunGatedAsync(async () => (await shell.RunAsync(command, cancellationToken).ConfigureAwait(false)).ToToolOutput(), cancellationToken));
}

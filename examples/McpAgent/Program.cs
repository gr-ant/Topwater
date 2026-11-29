// Copyright (c) Grant Miller. Licensed under the MIT License.

// End-to-end check: a real model triages an issue tracker that it can only reach through an MCP server mounted
// as the `tracker` command. The model is given one tool (bash) and no tool definitions for the tracker.
//
//   GEMINI_API_KEY=... dotnet run --project examples/McpAgent
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Threading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Topwater;
using Topwater.Mcp;

var key = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
if (string.IsNullOrEmpty(key)) { Console.Error.WriteLine("set GEMINI_API_KEY"); return 2; }

// ---------- a small issue tracker behind an MCP server ----------
var issues = new List<Issue>
{
    new(1, "Login page times out", "open", ["bug"], null),
    new(2, "Add dark mode", "open", ["feature"], null),
    new(3, "CSV export drops last row", "open", ["bug", "data"], "sam"),
    new(4, "Crash on empty upload", "open", ["bug"], null),
    new(5, "Typo on pricing page", "closed", ["bug"], null),
    new(6, "Webhook retries never stop", "open", ["bug", "api"], null),
    new(7, "Login times out (duplicate of #1)", "open", ["bug"], null),
    new(8, "Update onboarding copy", "open", ["docs"], null),
};
var comments = new List<(int id, string body)>();
var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
Issue Find(int id) => issues.FirstOrDefault(i => i.Id == id) ?? throw new ArgumentException($"no issue with id {id}");

Pipe toServer = new(), toClient = new();
var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), new McpServerOptions
{
    ServerInfo = new Implementation { Name = "tracker", Version = "1.0", Description = "The team's issue tracker" },
    ToolCollection =
    [
        McpServerTool.Create(([Description("open or closed")] string? state = null, [Description("Only issues with this label")] string? label = null) =>
                JsonSerializer.Serialize(issues.Where(i => (state is null || i.State == state) && (label is null || i.Labels.Contains(label))), json),
            new() { Name = "list_issues", Description = "List issues, optionally filtered by state and label" }),
        McpServerTool.Create(([Description("Issue id")] int id) => JsonSerializer.Serialize(Find(id), json),
            new() { Name = "get_issue", Description = "Show one issue" }),
        McpServerTool.Create(([Description("Issue id")] int id, [Description("Username to assign")] string? assignee = null, [Description("open or closed")] string? state = null) =>
            {
                var issue = Find(id);
                if (state is not null and not ("open" or "closed")) { throw new ArgumentException("state must be open or closed"); } issues[issues.IndexOf(issue)] = issue = issue with { Assignee = assignee ?? issue.Assignee, State = state ?? issue.State };
                return JsonSerializer.Serialize(issue, json);
            },
            new() { Name = "update_issue", Description = "Change an issue's assignee or state" }),
        McpServerTool.Create(([Description("Issue id")] int id, [Description("Comment text")] string body) =>
            {
                Find(id); comments.Add((id, body));
                return "comment added";
            },
            new() { Name = "add_comment", Description = "Add a comment to an issue" }),
        McpServerTool.Create(() => """["dana","sam","lee"]""", new() { Name = "list_users", Description = "List usernames that can be assigned" }),
    ],
});
using var stop = new CancellationTokenSource();

_ = server.RunAsync(stop.Token);
await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));

var shell = new Shell();
// The tracker is this demo's own in-memory data, so its tools run without an approver (see docs/programs.md).
await shell.MountMcpAsync("tracker", client, new McpMountOptions { RequiresApproval = _ => false });

// ---------- the agent loop ----------
const string Prompt = """
    The team's issue tracker is available as the `tracker` command. Please triage it:
    1. Issue 7 is a duplicate. Close it.
    2. Assign every remaining open issue labelled "bug" that has no assignee to dana, and add the comment "Triaged" to each.
    3. Write the ids you assigned to ~/triaged.txt, one per line, lowest first.
    4. Tell me how many open issues are left unassigned afterwards.
    """;
var run = await GeminiAgent.RunAsync(shell, Prompt, key, verbose: true);
var logPath = RunLog.NewPath("mcp-agent");
RunLog.Save(logPath, run);
string answer = run.Answer;
int commands = run.Commands.Count, failed = run.Commands.Count(c => c.ExitCode != 0);
stop.Cancel();

// ---------- checks against the tracker's real state ----------
int[] expected = [1, 4, 6];
string triaged = shell.Fs.IsFile("/home/agent/triaged.txt") ? shell.Fs.ReadAllText("/home/agent/triaged.txt") : "";
var checks = new (string label, bool ok)[]
{
    ("issue 7 is closed", Find(7).State == "closed"),
    ("issues 1, 4 and 6 are assigned to dana", expected.All(id => Find(id).Assignee == "dana")),
    ("no other issue changed", Find(2).Assignee is null && Find(8).Assignee is null && Find(3).Assignee == "sam" && Find(5).Assignee is null && Find(7).Assignee is null),
    ("each assigned issue got the comment, and nothing else did", comments.Select(c => c.id).Order().SequenceEqual(expected) && comments.All(c => c.body.Trim().Trim('"') == "Triaged")),
    ("~/triaged.txt lists 1, 4, 6", triaged.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).SequenceEqual(["1", "4", "6"])),
    ("answer says 2 open issues are unassigned", System.Text.RegularExpressions.Regex.IsMatch(answer, @"\b(2|two)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)),
};
Console.WriteLine($"\n=== MCP triage: {commands} commands, {failed} non-zero exits\n{answer}\n");
foreach (var (label, ok) in checks)
{
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {label}");
}

Console.WriteLine($"\n{(checks.All(c => c.ok) ? "PASSED" : "FAILED")} ({checks.Count(c => c.ok)}/{checks.Length})\ntranscript: {logPath}");
return checks.All(c => c.ok) ? 0 : 1;

internal record Issue(int Id, string Title, string State, string[] Labels, string? Assignee);

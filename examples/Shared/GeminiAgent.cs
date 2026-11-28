// Copyright (c) Grant Miller. Licensed under the MIT License.

// A minimal agent loop on the Gemini API, shared by the examples. The model gets one tool (bash) backed by a Topwater shell.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Topwater;

public sealed record AgentCommand(string Command, int ExitCode, string Stdout, string Stderr);
public sealed record AgentRun(string Answer, List<AgentCommand> Commands);

public static class GeminiAgent
{
    public const string DefaultSystem = "You are an autonomous agent working through a bash tool. Use the tool to inspect and act; " +
        "do not ask the user questions. When finished, reply with a short final answer.";

    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private static readonly string s_url = $"https://generativelanguage.googleapis.com/v1beta/models/{Environment.GetEnvironmentVariable("MODEL") ?? "gemini-flash-latest"}:generateContent";

    public static async Task<AgentRun> RunAsync(Shell shell, string prompt, string key, string? toolDescription = null, string system = DefaultSystem, int maxTurns = 30, bool verbose = false)
    {
        var tools = JsonNode.Parse($$"""[{"functionDeclarations":[{"name":"{{BashTool.Name}}","description":{{JsonSerializer.Serialize(toolDescription ?? BashTool.Description)}},"parameters":{{BashTool.InputSchemaJson}}}]}]""")!;
        var contents = new JsonArray { new JsonObject { ["role"] = "user", ["parts"] = new JsonArray { new JsonObject { ["text"] = prompt } } } };
        var commands = new List<AgentCommand>();
        for (int turn = 0; turn < maxTurns; turn++)
        {
            var request = new JsonObject
            {
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray { new JsonObject { ["text"] = system } } },
                ["contents"] = contents.DeepClone(), ["tools"] = tools.DeepClone(),
            };
            var content = (await CallAsync(request, key))?["candidates"]?[0]?["content"]?.DeepClone() ?? JsonNode.Parse("""{"role":"model","parts":[]}""")!;
            contents.Add(content);   // Echoed back verbatim, which keeps the model's thought signatures.
            var parts = content["parts"]?.AsArray() ?? [];
            var calls = parts.Where(p => p?["functionCall"] is not null).ToList();
            if (calls.Count == 0)
            {
                return new AgentRun(string.Concat(parts.Where(p => p?["thought"] is null).Select(p => p?["text"]?.GetValue<string>())).Trim(), commands);
            }

            var replies = new JsonArray();
            foreach (var call in calls)
            {
                string command = call!["functionCall"]!["args"]?["command"]?.GetValue<string>() ?? "";
                var result = await shell.RunAsync(command);
                commands.Add(new AgentCommand(command, result.ExitCode, result.Stdout, result.Stderr));
                if (verbose)
                {
                    Console.WriteLine($"  $ {command.Trim().Split('\n')[0]}\n    -> exit {result.ExitCode}{(result.Stderr.Trim().Length > 0 ? " | " + result.Stderr.Trim().Split('\n')[0] : "")}");
                }

                replies.Add(new JsonObject { ["functionResponse"] = new JsonObject { ["name"] = call["functionCall"]!["name"]!.GetValue<string>(), ["response"] = new JsonObject { ["output"] = result.ToToolOutput() } } });
            }
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = replies });
        }
        return new AgentRun("(turn limit reached)", commands);
    }

    private static async Task<JsonNode?> CallAsync(JsonObject request, string key)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, s_url) { Content = JsonContent.Create(request) };
            message.Headers.Add("x-goog-api-key", key);
            using var response = await s_http.SendAsync(message);
            var body = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
            {
                return JsonNode.Parse(body);
            }
            // Rate limits and server errors back off and retry.
            if ((int)response.StatusCode is not (429 or 500 or 503) || attempt == 6)
            {
                throw new InvalidOperationException($"model call failed: {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
            }

            await Task.Delay(TimeSpan.FromSeconds(5 * Math.Pow(2, attempt)));
        }
    }
}

/// <summary>
/// Saves every example run as JSON under ./runs (which git ignores), so a transcript is there when you need it.
/// </summary>
public static class RunLog
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    /// <summary>
    /// Gets a new path such as runs/harness-20261124-091500.json. Set LOG to choose the file yourself.
    /// </summary>
    public static string NewPath(string name)
    {
        if (Environment.GetEnvironmentVariable("LOG") is { Length: > 0 } chosen)
        {
            return chosen;
        }

        Directory.CreateDirectory("runs");
        return Path.Combine("runs", $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
    }

    public static void Save(string path, object data) => File.WriteAllText(path, JsonSerializer.Serialize(data, s_indented));
}

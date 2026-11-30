// Copyright (c) Grant Miller. Licensed under the MIT License.

// The agent loop from Topwater's examples/Shared/OpenRouterAgent.cs, changed so each tool call goes through a callback
// (the visualizer runs it, diffs the tree and pushes the event) and so it can be stopped.
using System.Text.Json;
using System.Text.Json.Nodes;
using Topwater;

public static class OpenRouterAgent
{
    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromMinutes(3) };
    public static string Model => Environment.GetEnvironmentVariable("MODEL") ?? "anthropic/claude-sonnet-5.5";
    private const string System = "You are an autonomous agent working through a bash tool. Use the tool to inspect and act; " +
        "do not ask the user questions. When finished, reply with a short final answer.";

    public static async Task<string> RunAsync(Shell shell, string prompt, string key, Func<string, CancellationToken, Task<string>> run, CancellationToken token, int maxTurns = 30)
    {
        var tools = JsonNode.Parse($$$"""[{"type":"function","function":{"name":"{{{BashTool.Name}}}","description":{{{JsonSerializer.Serialize(BashTool.Description)}}},"parameters":{{{BashTool.InputSchemaJson}}}}}]""")!;
        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = System },
            new JsonObject { ["role"] = "user", ["content"] = prompt },
        };
        for (int turn = 0; turn < maxTurns; turn++)
        {
            var request = new JsonObject { ["model"] = Model, ["messages"] = messages.DeepClone(), ["tools"] = tools.DeepClone() };
            var message = (await CallAsync(request, key, token))?["choices"]?[0]?["message"]?.DeepClone() ?? new JsonObject { ["role"] = "assistant", ["content"] = "" };
            messages.Add(message);
            var calls = message["tool_calls"]?.AsArray() ?? [];
            if (calls.Count == 0)
            {
                return (message["content"]?.GetValue<string>() ?? "").Trim();
            }

            foreach (var call in calls)
            {
                string command;
                try { command = JsonNode.Parse(call!["function"]!["arguments"]!.GetValue<string>())?["command"]?.GetValue<string>() ?? ""; }
                catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { command = ""; }
                var output = command.Trim().Length == 0 ? "(no output)" : await run(command, token);
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call!["id"]!.GetValue<string>(), ["content"] = output });
            }
        }
        return "(turn limit reached)";
    }

    private static async Task<JsonNode?> CallAsync(JsonObject request, string key, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions") { Content = JsonContent.Create(request) };
            message.Headers.Add("Authorization", $"Bearer {key}");
            using var response = await s_http.SendAsync(message, token);
            var body = await response.Content.ReadAsStringAsync(token);
            if (response.IsSuccessStatusCode && JsonNode.Parse(body) is { } json && json["error"] is null)
            {
                return json;
            }

            if ((int)response.StatusCode is not (200 or 429 or 500 or 502 or 503) || attempt == 4)
            {
                throw new InvalidOperationException($"model call failed: {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
            }

            await Task.Delay(TimeSpan.FromSeconds(5 * Math.Pow(2, attempt)), token);
        }
    }
}

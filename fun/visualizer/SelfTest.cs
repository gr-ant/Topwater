// Copyright (c) Grant Miller. Licensed under the MIT License.

// `dotnet run --project fun/visualizer -- --selftest`: checks the tree diff and the command heuristics on a demo machine.
using System.Text.Json;

internal static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        var machine = new Machine(".");
        var events = machine.Subscribe(out _);
        int failures = 0;

        async Task<JsonElement> Run(string command)
        {
            await machine.RunAsync(command, "test");
            JsonElement e;
            do
            {
                e = JsonDocument.Parse(await events.ReadAsync()).RootElement;
            }
            while (e.GetProperty("kind").GetString() != "command");
            return e;
        }

        void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "ok    " : "FAIL  ") + what);
            failures += ok ? 0 : 1;
        }

        static string[] Paths(JsonElement e, string name) =>
            e.GetProperty(name).EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.GetProperty("path").GetString()!).ToArray();

        var e = await Run("mkdir -p /work/a && echo hi > /work/a/x.txt && cp /work/a/x.txt /tmp/ && cd /work/a && rm /tmp/x.txt");
        Check(Paths(e, "created").SequenceEqual(["/work/a", "/work/a/x.txt"]), "created /work/a and x.txt");
        Check(Paths(e, "deleted").Length == 0, "the copy made and removed in one line leaves no deletion");
        Check(e.GetProperty("arcs").EnumerateArray().Any(a => a.GetProperty("to").GetString() == "/tmp/x.txt"), "cp arc to /tmp/x.txt");
        Check(e.GetProperty("cwd").GetString() == "/work/a", "cwd follows cd");

        e = await Run("cat x.txt ~/todo.txt | wc -l; echo more >> x.txt");
        Check(Paths(e, "modified").SequenceEqual(["/work/a/x.txt"]), "append is a write");
        Check(Paths(e, "reads").SequenceEqual(["/home/agent/todo.txt"]), "cat reads todo.txt (x.txt counts as written)");

        e = await Run("mv x.txt y.txt && cp nothere.txt /tmp/");
        Check(e.GetProperty("arcs").GetArrayLength() == 1, "failed cp draws no arc, mv still does");
        Check(Paths(e, "deleted").SequenceEqual(["/work/a/x.txt"]) && Paths(e, "created").SequenceEqual(["/work/a/y.txt"]), "mv is a delete plus a create");

        e = await Run("cd ~ && tar -czf /tmp/p.tgz project && mkdir -p /work/r && tar -xzf /tmp/p.tgz -C /work/r");
        Check(e.GetProperty("arcs").EnumerateArray().Any(a => a.GetProperty("op").GetString() == "tar")
            && e.GetProperty("arcs").EnumerateArray().Any(a => a.GetProperty("op").GetString() == "untar"), "tar and untar arcs");
        Check(Paths(e, "created").Contains("/work/r/project/src/main.py"), "extracted files appear");

        var words = Heuristics.SimpleCommands("a 'b c' \"d\\\"e\" > f 2>&1 | g; h && i # j");
        Check(words.Count == 4 && words[0].SequenceEqual(["a", "b c", "d\"e", ">", "f", "2>&1"]), "splitting and quoting");

        Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
        return failures == 0 ? 0 : 1;
    }
}

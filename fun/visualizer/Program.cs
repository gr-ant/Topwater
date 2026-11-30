// Copyright (c) Grant Miller. Licensed under the MIT License.

// Topwater machine visualizer: a live map of a virtual Topwater machine and what the agent does on it.
//
//   dotnet run --project fun/visualizer                    # http://127.0.0.1:8770
//   URL=http://127.0.0.1:9000 dotnet run --project fun/visualizer
//
// One shared Shell for the whole page (a local demo, so it binds to localhost). Everything runs in the in-memory
// machine; the only host reads are this repo's benchmark fixtures and transcripts, loaded for replay.
using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Topwater;

if (args.Contains("--selftest"))
{
    return await SelfTest.RunAsync();
}

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("URL") ?? "http://127.0.0.1:8770");
var app = builder.Build();

// The repo root, two levels above this project (dotnet run makes the project folder the content root).
var repo = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "../.."));

var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "index.html"));
var episodes = Episodes.Load(repo);
var key = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
var machine = new Machine(repo);

app.MapGet("/", () => Results.Content(page, "text/html; charset=utf-8"));
app.MapGet("/tree", () => Results.Json(machine.TreeJson()));
app.MapGet("/info", () => Results.Json(new
{
    episodes = episodes.Select((e, i) => new { id = i, e.Title, e.Prompt, steps = e.Commands.Count }),
    agent = key != null,
    model = OpenRouterAgent.Model,
}));
app.MapGet("/file", (string path) => Results.Json(new { path, text = machine.Preview(path) }));

app.MapGet("/events", async (HttpContext http, CancellationToken aborted) =>
{
    http.Response.ContentType = "text/event-stream";
    http.Response.Headers.CacheControl = "no-cache";
    var reader = machine.Subscribe(out var id);
    try
    {
        await http.Response.WriteAsync(": hello\n\n", aborted);
        await http.Response.Body.FlushAsync(aborted);
        await foreach (var json in reader.ReadAllAsync(aborted))
        {
            await http.Response.WriteAsync($"data: {json}\n\n", aborted);
            await http.Response.Body.FlushAsync(aborted);
        }
    }
    catch (OperationCanceledException) { }
    finally { machine.Unsubscribe(id); }
});

app.MapPost("/run", async (RunRequest r) =>
{
    if (r.Command is not { Length: > 0 and <= 20_000 } command)
    {
        return Results.BadRequest();
    }

    await machine.RunAsync(command, "you");
    return Results.Ok();
});

app.MapPost("/reset", async () => { await machine.StartJobAsync(_ => Task.CompletedTask, demo: true); return Results.Ok(); });
app.MapPost("/stop", () => { machine.Stop(); return Results.Ok(); });

app.MapPost("/replay", async (ReplayRequest r) =>
{
    if (r.Id < 0 || r.Id >= episodes.Count)
    {
        return Results.BadRequest();
    }

    var episode = episodes[r.Id];
    var delay = TimeSpan.FromMilliseconds(Math.Clamp(r.DelayMs, 0, 10_000));
    await machine.StartJobAsync(async token =>
    {
        machine.Note("replay", $"Replaying: {episode.Title}\n{episode.Prompt}");
        foreach (var command in episode.Commands)
        {
            await Task.Delay(delay, token);
            await machine.RunAsync(command, "replay", token);
        }
        machine.Note("replay", "Replay finished. Final answer:\n" + episode.Answer);
    }, demo: episode.Fixture == null, fixture: episode.Fixture);
    return Results.Ok();
});

app.MapPost("/agent", async (AgentRequest r) =>
{
    if (key == null || r.Prompt is not { Length: > 0 and <= 4000 } prompt)
    {
        return Results.BadRequest("Set OPENROUTER_API_KEY to use the live agent.");
    }

    await machine.StartJobAsync(async token =>
    {
        machine.Note("agent", $"Agent ({OpenRouterAgent.Model}) starts: {prompt}");
        var run = await OpenRouterAgent.RunAsync(machine.Shell, prompt, key, (command, ct) => machine.RunAsync(command, "agent", ct), token);
        machine.Note("agent", "Agent finished:\n" + run);
    }, demo: false, keep: true);
    return Results.Ok();
});

Console.WriteLine($"Topwater visualizer on {string.Join(", ", app.Urls.DefaultIfEmpty("http://127.0.0.1:8770"))}  (episodes: {episodes.Count}, live agent: {(key != null ? "on" : "off, set OPENROUTER_API_KEY")})");
await app.RunAsync();
return 0;

internal record RunRequest(string? Command);
internal record ReplayRequest(int Id, int DelayMs = 1200);
internal record AgentRequest(string? Prompt);

/// <summary>The one virtual machine, its event log and its SSE subscribers.</summary>
internal sealed class Machine(string repo)
{
    private const int MaxOutput = 4000, MaxPreview = 4000, MaxEvents = 300, MaxNodes = 20_000;
    private static readonly string[] s_skip = ["/proc", "/sys", "/dev"];   // Generated on the fly; not part of the map.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<int, Channel<string>> _subscribers = new();
    private readonly LinkedList<string> _log = new();
    private int _nextId, _seq;
    private CancellationTokenSource _job = new();

    public Shell Shell { get; private set; } = Demo();

    public ChannelReader<string> Subscribe(out int id)
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
        id = Interlocked.Increment(ref this._nextId);
        lock (this._log)
        {
            foreach (var e in this._log)
            {
                channel.Writer.TryWrite(e);   // Late joiners see the recent history in the log panel.
            }
        }

        this._subscribers[id] = channel;
        return channel.Reader;
    }

    public void Unsubscribe(int id) => this._subscribers.TryRemove(id, out _);

    private void Publish(object e, bool history = true)
    {
        var json = JsonSerializer.Serialize(e, JsonSerializerOptions.Web);
        if (history)
        {
            lock (this._log)
            {
                this._log.AddLast(json);
                while (this._log.Count > MaxEvents)
                {
                    this._log.RemoveFirst();
                }
            }
        }

        foreach (var s in this._subscribers.Values)
        {
            s.Writer.TryWrite(json);
        }
    }

    public void Note(string source, string text) => this.Publish(new { kind = "note", seq = Interlocked.Increment(ref this._seq), source, text = Clip(text, MaxOutput) });

    /// <summary>Stops any running replay or agent, optionally rebuilds the machine, then runs the job in the background.</summary>
    public async Task StartJobAsync(Func<CancellationToken, Task> job, bool demo, string? fixture = null, bool keep = false)
    {
        this.Stop();
        var cts = new CancellationTokenSource();
        await this._gate.WaitAsync();
        try
        {
            this._job = cts;
            if (!keep)
            {
                this.Shell = fixture != null ? Bench(repo, fixture) : Demo();
                lock (this._log)
                {
                    this._log.Clear();
                }

                this.Publish(new { kind = "reset", seq = Interlocked.Increment(ref this._seq) }, history: false);
            }
        }
        finally { this._gate.Release(); }
        _ = Task.Run(async () =>
        {
            try { await job(cts.Token); }
            catch (OperationCanceledException) { this.Note("system", "Stopped."); }
            catch (Exception e) { this.Note("system", "Error: " + e.Message); }
        });
    }

    public void Stop() => this._job.Cancel();

    /// <summary>Runs one command, diffs the tree around it and publishes what happened. Returns the tool output.</summary>
    public async Task<string> RunAsync(string command, string source, CancellationToken token = default)
    {
        await this._gate.WaitAsync(token);
        try
        {
            var shell = this.Shell;
            var before = this.Walk();
            var cwdBefore = shell.Cwd;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            ShellResult? result = null;
            string output;
            try
            {
                result = await shell.RunAsync(command, timeout.Token);
                output = result.ToToolOutput(MaxOutput);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { output = "[stopped after 20 seconds]"; }
            var after = this.Walk();
            var created = after.Keys.Where(p => !before.ContainsKey(p)).Order().ToList();
            var deleted = before.Keys.Where(p => !after.ContainsKey(p)).Order().ToList();
            var modified = after.Where(kv => !kv.Value.Dir && before.TryGetValue(kv.Key, out var b) && b != kv.Value).Select(kv => kv.Key).Order().ToList();
            var (reads, arcs) = Heuristics.Guess(command, cwdBefore, shell.Environment.GetValueOrDefault("HOME", "/home/agent"), before, after, result?.ExitCode == 0);
            reads.RemoveAll(p => created.Contains(p) || modified.Contains(p));
            this.Publish(new
            {
                kind = "command",
                seq = Interlocked.Increment(ref this._seq),
                source,
                command = Clip(command, 2000),
                output,
                exit = result?.ExitCode ?? 124,
                cwdBefore,
                cwd = shell.Cwd,
                created = created.Take(500).Select(p => new { path = p, dir = after[p].Dir, size = after[p].Size }),
                createdMore = Math.Max(0, created.Count - 500),
                modified = modified.Take(200),
                deleted = deleted.Take(500),
                reads = reads.Take(50),
                arcs = arcs.Take(50).Select(a => new { from = a.From, to = a.To, op = a.Op }),
            });
            return output;
        }
        finally { this._gate.Release(); }
    }

    public object TreeJson()
    {
        this._gate.Wait();
        try
        {
            var nodes = this.Walk();
            return new { seq = this._seq, cwd = this.Shell.Cwd, nodes = nodes.Select(kv => new object[] { kv.Key, kv.Value.Dir ? 1 : 0, kv.Value.Size }) };
        }
        finally { this._gate.Release(); }
    }

    public string Preview(string path)
    {
        try
        {
            var fs = this.Shell.Fs;
            using var root = fs.AsRoot();
            if (fs.IsDirectory(path))
            {
                return string.Join("\n", fs.List(path).Take(200));
            }

            var bytes = fs.ReadAllBytes(path);
            var text = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, MaxPreview));
            return text.Contains('\0') ? $"(binary, {bytes.Length} bytes)" : text + (bytes.Length > MaxPreview ? $"\n... ({bytes.Length - MaxPreview} more bytes)" : "");
        }
        catch (Exception e) { return "(" + e.Message + ")"; }
    }

    /// <summary>Every path under / (except the generated ones) with what is needed to spot a change.</summary>
    private Dictionary<string, Entry> Walk()
    {
        var fs = this.Shell.Fs;
        var map = new Dictionary<string, Entry>();
        var stack = new Stack<string>();
        stack.Push("/");
        using var root = fs.AsRoot();
        map["/"] = new Entry(true, 0, default);
        while (stack.Count > 0 && map.Count < MaxNodes)   // shortcut: a machine bigger than MaxNodes is cut off; page or stream the tree if that ever matters.
        {
            var dir = stack.Pop();
            IReadOnlyList<string> names;
            try { names = fs.List(dir); }
            catch (ShellException) { continue; }
            foreach (var name in names)
            {
                var path = dir == "/" ? "/" + name : dir + "/" + name;
                if (s_skip.Contains(path))
                {
                    continue;
                }

                FileStat st;
                try { st = fs.Stat(path, follow: false); }
                catch (ShellException) { continue; }
                map[path] = new Entry(st.IsDirectory, st.IsDirectory ? 0 : st.Size, st.Modified);
                if (st.IsDirectory)
                {
                    stack.Push(path);
                }
            }
        }
        return map;
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + $"\n... [{s.Length - max} more characters]";

    private static Shell Demo()
    {
        var shell = new Shell(new ShellOptions { Hostname = "sandbox" });
        var fs = shell.Fs;
        fs.CreateDirectory("/home/agent/project/src", parents: true);
        fs.CreateDirectory("/home/agent/project/docs", parents: true);
        fs.WriteAllText("/home/agent/project/README.md", "# Demo project\n\nA tiny tree to watch the agent work in.\n");
        fs.WriteAllText("/home/agent/project/src/main.py", "print('hello from the virtual machine')\n");
        fs.WriteAllText("/home/agent/project/src/util.py", "def add(a, b):\n    return a + b\n");
        fs.WriteAllText("/home/agent/project/docs/notes.txt", "todo: ship the visualizer\n");
        fs.WriteAllText("/home/agent/todo.txt", "1. look around\n2. change things\n");
        fs.SetOwner("/home/agent", "agent", recursive: true);
        fs.CreateDirectory("/work");   // A scratch area the agent may write to, outside its home.
        fs.SetOwner("/work", "agent");
        return shell;
    }

    /// <summary>The benchmark's arm A machine: its fixtures in the home directory and its git repository built.</summary>
    private static Shell Bench(string repo, string fixtures)
    {
        var shell = new Shell(new ShellOptions { Hostname = "sandbox" });
        var fs = shell.Fs;
        foreach (var file in Directory.EnumerateFiles(fixtures, "*", SearchOption.AllDirectories).Order())
        {
            var rel = Path.GetRelativePath(fixtures, file).Replace('\\', '/');
            var path = "/home/agent/" + (rel.EndsWith(".log.txt") ? rel[..^4] : rel);   // As the benchmark does.
            fs.CreateDirectory(VirtualFileSystem.GetParent(path), parents: true);
            fs.WriteAllBytes(path, File.ReadAllBytes(file));
        }
        fs.SetOwner("/home/agent", "agent", recursive: true);
        fs.CreateDirectory("/work");   // A scratch area the agent may write to, outside its home.
        fs.SetOwner("/work", "agent");
        var setup = Path.Combine(repo, "benchmarks/fixtures/setup_repo.sh");
        if (File.Exists(setup))
        {
            shell.RunAsync("(\n" + File.ReadAllText(setup) + ")").GetAwaiter().GetResult();
        }

        return shell;
    }
}

internal readonly record struct Entry(bool Dir, long Size, DateTime Modified);

// web/machine.js ports Machine and Heuristics to JavaScript for the static site: change both together.
/// <summary>Guesses reads and copy/move arcs from the command text; the tree diff gives the rest.</summary>
internal static class Heuristics
{
    private static readonly HashSet<string> s_readers = ["cat", "head", "tail", "less", "more", "grep", "egrep", "fgrep", "rg", "wc", "jq", "awk", "sed", "sort", "uniq", "cut", "diff", "cmp", "md5sum", "sha1sum", "sha256sum", "file", "to-markdown", "nl", "tac", "od", "xxd", "column", "paste", "join", "comm", "base64", "source", ".", "bash", "sh", "yq", "csvlook", "strings"];
    private static readonly HashSet<string> s_copiers = ["cp", "mv", "ln", "rsync", "install"];

    public static (List<string> Reads, List<(string From, string To, string Op)> Arcs) Guess(string command, string cwd, string home, Dictionary<string, Entry> before, Dictionary<string, Entry> after, bool ok)
    {
        var reads = new List<string>();
        var arcs = new List<(string, string, string)>();
        foreach (var words in SimpleCommands(command))
        {
            var w = words.SkipWhile(x => x.Contains('=') && !x.StartsWith('-') && !x.StartsWith('=')).ToList();
            while (w.Count > 0 && w[0] is "sudo" or "env" or "time" or "nice" or "xargs" or "command" or "exec")
            {
                w.RemoveAt(0);
            }

            // Input redirections read a file whatever the command is.
            for (int i = 0; i < w.Count; i++)
            {
                if (w[i] == "<" && i + 1 < w.Count)
                {
                    AddRead(Resolve(w[i + 1]));
                }
            }

            w = Strip(w);
            if (w.Count == 0)
            {
                continue;
            }

            var name = w[0];
            var args = w.Skip(1).ToList();
            var plain = args.Where(a => !a.StartsWith('-')).SelectMany(Expand).ToList();
            if (name == "cd")
            {
                cwd = args.Count == 0 ? home : args[0] == "-" ? cwd : Resolve(args[0]);
            }
            else if (s_readers.Contains(name))
            {
                plain.ForEach(AddRead);
            }
            else if (s_copiers.Contains(name) && plain.Count >= 2)
            {
                var dest = plain[^1];
                foreach (var src in plain[..^1])
                {
                    var target = after.TryGetValue(dest, out var d) && d.Dir && src != dest ? dest + "/" + VirtualFileSystem.GetName(src) : dest;
                    arcs.Add((src, target, name == "install" ? "cp" : name));
                }
            }
            else if (name == "tar" && args.Count > 0)
            {
                Tar(args);
            }
            else if (name is "zip" && plain.Count >= 2)
            {
                plain.Skip(1).ToList().ForEach(s => arcs.Add((s, plain[0], "zip")));
            }
            else if (name is "unzip" && plain.Count >= 1)
            {
                arcs.Add((plain[0], args.SkipWhile(a => a != "-d").Skip(1).Select(Resolve).FirstOrDefault() ?? cwd, "unzip"));
            }
        }

        // Only arcs that look real: after a failure, only those whose target exists; a later step of the line may delete it.
        return (reads.Distinct().ToList(), arcs.Distinct().Where(a => ok ? before.ContainsKey(a.Item1) || after.ContainsKey(a.Item1) : after.ContainsKey(a.Item2)).ToList());

        string Resolve(string p) => VirtualFileSystem.Normalize(cwd, p == "~" ? home : p.StartsWith("~/") ? home + p[1..] : p.Replace("$HOME", home));

        void AddRead(string p)
        {
            if ((before.TryGetValue(p, out var e) || after.TryGetValue(p, out e)) && !e.Dir)
            {
                reads.Add(p);
            }
        }

        // Paths a word names: resolved, with a * or ? in its last part matched against the directory before the command.
        IEnumerable<string> Expand(string word)
        {
            var p = Resolve(word);
            var name = VirtualFileSystem.GetName(p);
            if (!name.Contains('*') && !name.Contains('?'))
            {
                return [p];
            }

            var dir = VirtualFileSystem.GetParent(p);
            return before.Keys.Where(k => VirtualFileSystem.GetParent(k) == dir && FileSystemName.MatchesSimpleExpression(name, VirtualFileSystem.GetName(k), ignoreCase: false)).Order().Take(50);
        }

        void Tar(List<string> args)
        {
            var flags = args[0].TrimStart('-');
            string? archive = null;
            string target = cwd;
            var files = new List<string>();
            for (int i = 0; i < args.Count; i++)
            {
                var a = args[i];
                if (i == 0 || a.StartsWith('-'))
                {
                    var f = a.TrimStart('-');
                    if (a.StartsWith("--file="))
                    {
                        archive = Resolve(a[7..]);
                    }
                    else if (!a.StartsWith("--") && f.EndsWith('f') && i + 1 < args.Count)
                    {
                        archive = Resolve(args[++i]);
                    }
                    else if (a == "-C" && i + 1 < args.Count)
                    {
                        target = Resolve(args[++i]);
                    }

                    flags += i == 0 ? "" : f;
                }
                else
                {
                    files.AddRange(Expand(a));
                }
            }

            if (archive == null)
            {
                return;
            }

            if (flags.Contains('c') || flags.Contains('r'))
            {
                files.ForEach(s => arcs.Add((s, archive, "tar")));
            }
            else if (flags.Contains('x'))
            {
                arcs.Add((archive, target, "untar"));
            }
            else if (flags.Contains('t'))
            {
                AddRead(archive);
            }
        }
    }

    /// <summary>Drops output redirections and their targets (the diff sees those writes).</summary>
    private static List<string> Strip(List<string> w)
    {
        var r = new List<string>();
        for (int i = 0; i < w.Count; i++)
        {
            if (w[i] is ">" or ">>" or "<" or "2>" or "2>>" or "&>" or "&>>" or ">|")
            {
                i++;
            }
            else if (!w[i].StartsWith("2>&") && !w[i].StartsWith(">&"))
            {
                r.Add(w[i]);
            }
        }

        return r;
    }

    /// <summary>
    /// Splits a command line into simple commands of words: quotes removed, split on ; &amp;&amp; || | &amp; newlines and
    /// subshell or brace parentheses. shortcut: no $(...) nesting, loops or functions; a real parse would use Topwater's parser,
    /// which is internal.
    /// </summary>
    public static List<List<string>> SimpleCommands(string line)
    {
        var all = new List<List<string>>();
        var words = new List<string>();
        var word = new StringBuilder();
        bool inWord = false;
        void EndWord()
        {
            if (inWord)
            {
                words.Add(word.ToString());
            }

            word.Clear();
            inWord = false;
        }

        void EndCommand()
        {
            EndWord();
            if (words.Count > 0)
            {
                all.Add(words);
            }

            words = [];
        }

        for (int i = 0; i < line.Length && all.Count < 200; i++)
        {
            char c = line[i];
            if (c == '\'')
            {
                inWord = true;
                int end = line.IndexOf('\'', i + 1);
                end = end < 0 ? line.Length : end;
                word.Append(line, i + 1, end - i - 1);
                i = end;
            }
            else if (c == '"')
            {
                inWord = true;
                for (i++; i < line.Length && line[i] != '"'; i++)
                {
                    if (line[i] == '\\' && i + 1 < line.Length)
                    {
                        i++;
                    }

                    word.Append(line[i]);
                }
            }
            else if (c == '\\' && i + 1 < line.Length)
            {
                inWord = true;
                if (line[++i] != '\n')
                {
                    word.Append(line[i]);
                }
            }
            else if (c is ';' or '|' or '\n' or '(' or ')' or '{' or '}' && !(c is '{' or '}' && inWord) || (c == '&' && !(i + 1 < line.Length && line[i + 1] == '>') && !(i > 0 && line[i - 1] is '>' or '<')))
            {
                EndCommand();
            }
            else if (c is '<' or '>')
            {
                if (word.Length > 0 && word.ToString() is not ("2" or "&"))
                {
                    EndWord();
                }

                inWord = true;
                word.Append(c);
                while (i + 1 < line.Length && line[i + 1] is '>' or '&' or '|' && word.Length < 3)
                {
                    word.Append(line[++i]);
                }

                if (!(word.ToString().EndsWith('&') && i + 1 < line.Length && char.IsDigit(line[i + 1])))
                {
                    EndWord();
                }
            }
            else if (char.IsWhiteSpace(c))
            {
                EndWord();
            }
            else if (c == '#' && !inWord)
            {
                while (i + 1 < line.Length && line[i + 1] != '\n')
                {
                    i++;
                }
            }
            else
            {
                inWord = true;
                word.Append(c);
            }
        }

        EndCommand();
        return all;
    }
}

internal sealed record Episode(string Title, string Prompt, List<string> Commands, string Answer, string? Fixture);

internal static class Episodes
{
    /// <summary>The built-in tour plus every recorded benchmark transcript that used the bash tool.</summary>
    public static List<Episode> Load(string repo)
    {
        // The static site's copy of the tour is in web/episodes.mjs: change both together.
        var list = new List<Episode>
        {
            new("Demo tour: create, copy, move, archive, delete", "A scripted walk through the common file actions.",
            [
                "ls -la ~",
                "cat ~/project/README.md ~/todo.txt",
                "mkdir -p /work/a && echo hi > /work/a/x.txt",
                "cp /work/a/x.txt /tmp/",
                "cd /work/a",
                "rm /tmp/x.txt",
                "cp -r ~/project /work/project-copy",
                "echo 'print(add(2, 3))' >> /work/project-copy/src/main.py",
                "grep -rn add ~/project/src",
                "mv /work/project-copy/docs/notes.txt /work/a/",
                "cd ~ && tar -czf /tmp/project.tgz project",
                "mkdir -p /work/restore && tar -xzf /tmp/project.tgz -C /work/restore",
                "rm -rf /work/project-copy",
                "ln -s ~/todo.txt /work/a/todo-link",
                "cd /work/restore/project && wc -l src/*.py",
            ], "(scripted)", null),
        };
        // Saved live agent runs (fun/visualizer/episodes/*.json), replayed on the demo machine they ran on.
        var saved = Path.Combine(repo, "fun/visualizer/episodes");
        foreach (var file in Directory.Exists(saved) ? Directory.EnumerateFiles(saved, "*.json").Order() : Enumerable.Empty<string>())
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var e = doc.RootElement;
                list.Add(new(e.GetProperty("title").GetString()!, e.GetProperty("prompt").GetString()!,
                    [.. e.GetProperty("commands").EnumerateArray().Select(c => c.GetString()!)], e.GetProperty("answer").GetString()!, null));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Not a saved episode: skipped.
            }
        }

        var dir = Path.Combine(repo, "benchmarks/results/examples");
        var fixture = Path.Combine(repo, "benchmarks/fixtures/home");
        if (!Directory.Exists(dir) || !Directory.Exists(fixture))
        {
            return list;
        }

        foreach (var file in Directory.EnumerateFiles(dir, "*.json").Order())
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                var commands = new List<string>();
                var answer = "";
                foreach (var m in root.GetProperty("messages").EnumerateArray())
                {
                    if (m.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var call in calls.EnumerateArray())
                        {
                            var fn = call.GetProperty("function");
                            if (fn.GetProperty("name").GetString() == "bash"
                                && JsonDocument.Parse(fn.GetProperty("arguments").GetString() ?? "{}").RootElement.TryGetProperty("command", out var c))
                            {
                                commands.Add(c.GetString() ?? "");
                            }
                        }
                    }
                    else if (m.GetProperty("role").GetString() == "assistant" && m.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    {
                        answer = content.GetString() ?? "";
                    }
                }

                if (commands.Count > 0)
                {
                    list.Add(new(root.GetProperty("key").GetString() ?? Path.GetFileName(file), root.GetProperty("prompt").GetString() ?? "", commands, answer, fixture));
                }
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        }

        return list;
    }
}

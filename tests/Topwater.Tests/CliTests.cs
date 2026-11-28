// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Topwater.Cli;

namespace Topwater.Tests;

/// <summary>
/// Tests the topwater command and its MCP server.
/// </summary>
public sealed class CliTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("topwater-cli-").FullName;
    public void Dispose() => Directory.Delete(this._dir, recursive: true);
    private string P(string name) => Path.Combine(this._dir, name);

    private static async Task<(int Code, string Out, string Err)> PipedAsync(string stdin, params string[] args)
    {
        StringWriter o = new(), e = new();
        var code = await Topwater.Cli.Cli.RunAsync(args, new Io(new StringReader(stdin), o, e, Terminal: false), CancellationToken.None);
        return (code, o.ToString(), e.ToString());
    }

    private static Task<(int Code, string Out, string Err)> Cli(params string[] args) => PipedAsync("", args);

    /// <summary>
    /// The server as <c>topwater mcp</c> builds it talks to a real MCP client over in-memory pipes.
    /// </summary>
    private static async Task<(McpClient Client, Func<Task> Stop)> ConnectAsync(Machine machine)
    {
        Pipe toServer = new(), toClient = new();
        var server = McpServerCommand.Create(machine, toServer.Reader.AsStream(), toClient.Writer.AsStream());
        var stop = new CancellationTokenSource();
        var running = server.RunAsync(stop.Token);
        var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));
        return (client, async () =>
        {
            await client.DisposeAsync();
            stop.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            await server.DisposeAsync();
        }
        );
    }

    private static async Task<string> BashAsync(McpClient client, string command)
    {
        var result = await client.CallToolAsync("bash", new Dictionary<string, object?> { ["command"] = command });
        return Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
    }

    [Fact]
    public async Task McpServerOffersTheBashToolAsync()
    {
        var (client, stop) = await ConnectAsync(Machine.Open(new MachineOptions(), TextWriter.Null));
        try
        {
            Assert.Equal("topwater", client.ServerInfo?.Name);
            var tool = Assert.Single(await client.ListToolsAsync());
            Assert.Equal("bash", tool.Name);
            Assert.Equal(McpServerCommand.Description, tool.Description);
            Assert.StartsWith("Run a command in a sandboxed Linux shell", tool.Description);
            Assert.DoesNotContain("live interfaces", tool.Description); // No app programs sit behind the standalone server.
            Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(BashTool.InputSchemaJson).RootElement, tool.JsonSchema));

            Assert.Equal("(no output)", await BashAsync(client, "cd /tmp && x=5 && echo hi > a.txt"));
            Assert.Equal("/tmp\n5 hi\n", await BashAsync(client, "pwd; echo $x $(cat a.txt)"));
            Assert.Equal("cat: nope: No such file or directory\n[exit code 1]", await BashAsync(client, "cat nope"));
            // There is no host access by default, so the host's files are not there.
            Assert.Contains("No such file or directory", await BashAsync(client, $"ls {this._dir}"));
        }
        finally { await stop(); }
    }

    [Fact]
    public async Task McpServerSavesStateAfterEveryCallAsync()
    {
        var options = new MachineOptions { State = this.P("machine.zip") };
        var (client, stop) = await ConnectAsync(Machine.Open(options, TextWriter.Null));
        try
        {
            await BashAsync(client, "echo kept > notes.txt; cd /tmp");
            Assert.True(File.Exists(this.P("machine.zip")));   // It was saved before the server stopped.
        }
        finally { await stop(); }

        var (again, stop2) = await ConnectAsync(Machine.Open(options, TextWriter.Null));
        try { Assert.Equal("/tmp\nkept\n", await BashAsync(again, "pwd; cat ~/notes.txt")); }
        finally { await stop2(); }
    }

    [Fact]
    public async Task McpServerAnswersEveryRequestReadBeforeEndOfInputAsync()
    {
        // A script pipes its requests in and closes the pipe, as `printf ... | topwater mcp` does.
        Pipe toServer = new(), toClient = new();
        var server = McpServerCommand.Create(Machine.Open(new MachineOptions(), TextWriter.Null), toServer.Reader.AsStream(), toClient.Writer.AsStream());
        var output = new StreamReader(toClient.Reader.AsStream()).ReadToEndAsync();
        var running = server.RunAsync();
        string[] lines =
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"bash","arguments":{"command":"sleep 0.3; echo slow"}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"bash","arguments":{"command":"echo fast"}}}""",
        ];
        await toServer.Writer.WriteAsync(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        await toServer.Writer.CompleteAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        await server.DisposeAsync();
        await toClient.Writer.CompleteAsync();

        var answers = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)
            .Where(m => m.TryGetProperty("id", out _)).ToDictionary(m => m.GetProperty("id").GetInt32());
        Assert.Equal([1, 2, 3, 4], answers.Keys.Order());
        Assert.Equal("topwater", answers[1].GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("bash", answers[2].GetProperty("result").GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.Equal("slow\n", answers[3].GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("fast\n", answers[4].GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task StateThatCannotBeWrittenFailsAtStartAsync()
    {
        File.WriteAllText(this.P("file"), "");
        var state = Path.Combine(this.P("file"), "machine.topwater");   // A folder that is a file is never writable.
        foreach (var command in new[] { new[] { "run", "--state", state, "echo ran" }, ["mcp", "--state", state], ["shell", "--state", state] })
        {
            var (code, stdout, stderr) = await Cli(command);
            Assert.Equal(2, code);
            Assert.Equal("", stdout);
            Assert.Contains($"--state {state}: cannot be written", stderr);
        }
        // The commands that only read --state still work.
        await Cli("run", "--state", this.P("m.topwater"), "echo kept > f");
        Assert.Equal(0, (await Cli("export", "--state", this.P("m.topwater"), this.P("copy.topwater"))).Code);
        Assert.False(File.Exists(this.P("m.topwater.tmp")));
    }

    [Fact]
    public void FailedSaveMakesCloseFail()
    {
        Directory.CreateDirectory(this.P("sub"));
        var log = new StringWriter();
        var machine = Machine.Open(new MachineOptions { State = Path.Combine(this.P("sub"), "m.topwater") }, log);
        Directory.Delete(this.P("sub"));   // It is gone after the start check.
        Assert.False(machine.Close());   // run, shell and mcp then exit with 1.
        Assert.Contains("could not save", log.ToString());
    }

    [Fact]
    public async Task RunPassesOutputAndExitCodeThroughAsync()
    {
        var (code, stdout, stderr) = await Cli("run", "echo out; echo err >&2; exit 3");
        Assert.Equal((3, "out\n", "err\n"), (code, stdout, stderr));
        // Words after the first belong to the command, options included.
        var echo = await Cli("run", "echo", "-n", "x", "|", "wc", "-c");   // They are joined with spaces and parsed by the shell, as ssh does.
        Assert.Equal((0, "1\n"), (echo.Code, echo.Out));
        Assert.Equal(124, (await Cli("run", "--timeout", "0.5", "sleep 10")).Code);
    }

    [Fact]
    public async Task StatePersistsBetweenRunsAsync()
    {
        Assert.Equal(0, (await Cli("run", "--state", this.P("m.zip"), "cd /tmp && echo 1 > f && export V=2")).Code);
        Assert.Equal("/tmp 1 2\n", (await Cli("run", "--state", this.P("m.zip"), "echo $PWD $(cat f) $V")).Out);
        // --from starts from a snapshot without changing it.
        Assert.Equal(0, (await Cli("run", "--from", this.P("m.zip"), "rm /tmp/f")).Code);
        Assert.Equal("1\n", (await Cli("run", "--from", this.P("m.zip"), "cat /tmp/f")).Out);
    }

    [Fact]
    public async Task ImportCopiesInAndExportCopiesOutAsync()
    {
        Directory.CreateDirectory(this.P("proj/sub"));
        File.WriteAllText(this.P("proj/sub/a.txt"), "code\n");
        File.WriteAllBytes(this.P("proj/blob.bin"), [0xff, 0x00, 0xfe]);
        File.WriteAllText(this.P("secret.txt"), "host secret");
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(this.P("proj/link.txt"), this.P("secret.txt"));
        }

        var (code, stdout, _) = await Cli("run", "--import", this.P("proj") + ":/home/agent/proj", "--export", "/home/agent/proj:" + this.P("out"),
            "cd proj && cat sub/a.txt && wc -c < blob.bin && ls && stat -c %U sub/a.txt && echo new > sub/b.txt && rm sub/a.txt");
        Assert.Equal(0, code);
        Assert.Equal("code\n3\nblob.bin\nsub\nagent\n", stdout);   // The symlink is neither followed nor copied.
        Assert.Equal("new\n", File.ReadAllText(this.P("out/sub/b.txt")));
        Assert.Equal([0xff, 0x00, 0xfe], File.ReadAllBytes(this.P("out/blob.bin")));
        Assert.False(File.Exists(this.P("out/sub/a.txt")));
        Assert.Equal("code\n", File.ReadAllText(this.P("proj/sub/a.txt")));   // It is a copy, so the host's files are untouched.

        Assert.Equal(2, (await Cli("run", "--import", this.P("missing") + ":/x", "true")).Code);
        Directory.CreateDirectory(this.P("big"));
        File.WriteAllBytes(this.P("big/f"), new byte[2 << 20]);
        var full = await Cli("run", "--disk", "1", "--import", this.P("big") + ":/x", "true");
        Assert.Equal(2, full.Code);
        Assert.Contains("more than the", full.Err);
    }

    [Fact]
    public async Task ExportNeverWritesThroughAHostLinkAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(this.P("out"));
        Directory.CreateDirectory(this.P("elsewhere"));
        Directory.CreateSymbolicLink(this.P("out/d"), this.P("elsewhere"));
        var (_, _, stderr) = await Cli("run", "--export", "/tmp/x:" + this.P("out"), "mkdir -p /tmp/x/d && echo hi > /tmp/x/d/f && echo ok > /tmp/x/g");
        Assert.Contains("skipped /tmp/x/d", stderr);
        Assert.Empty(Directory.GetFiles(this.P("elsewhere")));
        Assert.Equal("ok\n", File.ReadAllText(this.P("out/g")));
    }

    /// <summary>
    /// The agent's links never lead the export anywhere. A loop, a link to / and a dangling link are skipped with a note, a
    /// link to a file inside goes out as a copy, the rest of the tree still arrives, and nothing hangs.
    /// </summary>
    [Fact]
    public async Task ExportNeverFollowsTheMachinesLinksAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var run = Cli("run", "--export", "/tmp/x:" + this.P("out"),
            "mkdir -p /tmp/x/d && echo hi > /tmp/x/d/f && ln -s . /tmp/x/self && ln -s / /tmp/x/root && ln -s nowhere /tmp/x/dang && ln -s d/f /tmp/x/inside && ln -s /etc/hostname /tmp/x/out && echo ok > /tmp/x/z");
        var (code, _, stderr) = await run.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(0, code);
        foreach (var skipped in new[] { "self", "root", "dang", "out" })
        {
            Assert.Contains($"skipped /tmp/x/{skipped}", stderr);
        }

        var files = Directory.GetFileSystemEntries(this.P("out"), "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(this.P("out"), p)).Order(StringComparer.Ordinal);
        Assert.Equal(["d", "d/f", "inside", "z"], files);
        Assert.Equal("hi\n", File.ReadAllText(this.P("out/inside")));
        Assert.Null(new FileInfo(this.P("out/inside")).LinkTarget);
    }

    [Fact]
    public async Task SnapshotSaveInfoAndPipedScriptsAsync()
    {
        Directory.CreateDirectory(this.P("data"));
        File.WriteAllText(this.P("data/x.csv"), "a,b\n1,2\n");
        Assert.Equal(0, (await Cli("snapshot", "save", this.P("base.zip"), "--import", this.P("data") + ":data")).Code);
        var info = (await Cli("snapshot", "info", this.P("base.zip"))).Out;
        Assert.Contains("topwater-snapshot version 2", info); // The machine has symbolic links (/etc/os-release, /proc/self).
        Assert.Contains("agent@topwater, cwd /home/agent", info);

        // Piped stdin is one script, so multi-line constructs work, and the exit code comes back.
        var (code, stdout, _) = await PipedAsync("for f in data/*.csv; do\n  wc -l < \"$f\"\ndone\nexit 5\n", "--from", this.P("base.zip"));
        Assert.Equal((5, "2\n"), (code, stdout));
        var load = await PipedAsync("wc -l < data/x.csv", "snapshot", "load", this.P("base.zip"));
        Assert.Equal((0, "2\n"), (load.Code, load.Out));

        File.WriteAllText(this.P("bad.zip"), "not a zip");
        var bad = await Cli("snapshot", "info", this.P("bad.zip"));
        Assert.Equal(2, bad.Code);
        Assert.Contains("not a valid Topwater snapshot", bad.Err);

        // Load accepts this manifest but the summary reads more of it; the result is an error, not a crash with a stack trace.
        File.Copy(this.P("base.zip"), this.P("nofiles.zip"), overwrite: true);
        using (var zip = new System.IO.Compression.ZipArchive(File.Open(this.P("nofiles.zip"), FileMode.Open), System.IO.Compression.ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            System.Text.Json.Nodes.JsonObject m;
            using (var s = entry.Open())
            {
                m = System.Text.Json.Nodes.JsonNode.Parse(s)!.AsObject();
            }

            m.Remove("files");
            entry.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(m.ToJsonString());
        }
        var nofiles = await Cli("snapshot", "info", this.P("nofiles.zip"));
        Assert.Equal(2, nofiles.Code);
        Assert.StartsWith("topwater: ", nofiles.Err);
    }

    [Fact]
    public async Task UsageErrorsAndCommandsFromOtherBuildsAsync()
    {
        Assert.Contains("topwater mcp", (await Cli("--help")).Out);
        Assert.Equal(2, (await Cli("run")).Code);
        Assert.Equal(2, (await Cli("--bogus")).Code);
        Assert.Equal(2, (await Cli("run", "--import", "nocolon", "true")).Code);
        foreach (var name in new[] { "export", "import", "replay" })
        {
            Assert.Equal(2, (await Cli(name)).Code);
        }

        Assert.Contains("--state STATE is required", (await Cli("import", this.P("x.topwater"))).Err);
        Assert.Contains("only --timeout and --disk apply", (await Cli("replay", this.P("x.topwater"), "--state", this.P("s"))).Err);
    }

    private static string Recordings(string name) => Path.Combine(AppContext.BaseDirectory, "../../../recordings", name);

    [Fact]
    public async Task ExportImportAndReplayTopwaterFilesAsync()
    {
        // Export writes the machine from the options; import puts a file's machine into the state file.
        Assert.Equal(0, (await Cli("run", "--state", this.P("m.topwater"), "echo hi > f.txt; x=1")).Code);
        var exported = await Cli("export", "--state", this.P("m.topwater"), this.P("copy.topwater"));
        Assert.Equal((0, $"exported {this.P("copy.topwater")}\n"), (exported.Code, exported.Out));
        Assert.Equal(0, (await Cli("import", this.P("copy.topwater"), "--state", this.P("other.topwater"))).Code);
        Assert.Equal("hi\n", (await Cli("run", "--state", this.P("other.topwater"), "cat f.txt")).Out);

        // For an older JSON Lines recording, export converts it with its history, and import takes the machine after its last call.
        var converted = await Cli("export", "--from", Recordings("basics.jsonl"), this.P("basics.topwater"));
        Assert.Equal($"exported {this.P("basics.topwater")} (6 calls)\n", converted.Out);
        Assert.Equal(6, Recording.Load(this.P("basics.topwater")).Calls.Count);
        Assert.Contains("history   6 calls, 3 checkpoints", (await Cli("snapshot", "info", this.P("basics.topwater"))).Out);
        Assert.Equal(0, (await Cli("import", Recordings("basics.jsonl"), "--state", this.P("b.topwater"))).Code);
        Assert.Equal("north 220.00\n", (await Cli("run", "--state", this.P("b.topwater"), "head -1 ~/report.txt")).Out);
        Assert.Contains("has history, which is written as it is", (await Cli("export", "--from", this.P("basics.topwater"), "--import", $"{this._dir}:/x", this.P("y.topwater"))).Err);

        // Replay exits with 0 when every call matches, and with 1 and the report when one doesn't.
        var replay = await Cli("replay", this.P("basics.topwater"));
        Assert.Equal(0, replay.Code);
        Assert.StartsWith("replay on topwater", replay.Out);
        Assert.Contains("6/6 calls match", replay.Out);
        var r = Recording.Load(this.P("basics.topwater"));
        r.Calls[1] = r.Calls[1] with { Stdout = "changed\n" };
        r.Save(this.P("bad.topwater"));
        var bad = await Cli("replay", this.P("bad.topwater"));
        Assert.Equal(1, bad.Code);
        Assert.Contains("5/6 calls match", bad.Out);
        Assert.Contains("stdout line 1: expected \"changed\"", bad.Out);
        // A recording given as --state would be rewritten as the machine alone, so it is refused and the file is left untouched.
        var before = File.ReadAllBytes(this.P("basics.topwater"));
        var run = await Cli("run", "--state", this.P("basics.topwater"), "echo hi");
        Assert.Equal(2, run.Code);
        Assert.Contains("--from", run.Err);
        Assert.Equal(2, (await Cli("import", this.P("basics.topwater"), "--state", this.P("basics.topwater"))).Code);
        Assert.Equal(before, File.ReadAllBytes(this.P("basics.topwater")));
        Assert.Equal("hi\n", (await Cli("run", "--from", this.P("basics.topwater"), "echo hi")).Out);
        // A snapshot has nothing to replay, and a header with a bad user is a bad file; both exit with 2.
        Assert.Contains("no recorded calls", (await Cli("replay", this.P("m.topwater"))).Err);
        Assert.Equal(2, (await Cli("replay", this.P("m.topwater"))).Code);
        File.WriteAllText(this.P("junk.topwater"), "PK junk");
        Assert.Contains("not a valid Topwater recording", (await Cli("replay", this.P("junk.topwater"))).Err);
    }
}

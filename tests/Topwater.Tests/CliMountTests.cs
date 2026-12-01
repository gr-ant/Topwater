// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Topwater.Cli;
using Topwater.Mcp.Server;

namespace Topwater.Tests;

/// <summary>
/// Tests <c>topwater mount</c>: adding host files, folders, sites, programs and MCP servers to a running session through its
/// control channel, and that only the user, never the agent, can.
/// </summary>
[Collection("CliMount")]
public sealed class CliMountTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("topwater-mount-").FullName;
    private readonly List<ControlServer> _servers = [];

    private string Run => Path.Combine(this._dir, "run");
    private string Host(string name) => Path.Combine(this._dir, name);

    public Task InitializeAsync()
    {
        ControlChannel.DirectoryOverride = this.Run;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var server in this._servers)
        {
            await server.DisposeAsync();
        }

        ControlChannel.DirectoryOverride = null;
        Directory.Delete(this._dir, recursive: true);
    }

    private (Machine Machine, ControlServer Server) Start(string session = "s", params string[] allow)
    {
        var options = new MachineOptions { Session = session };
        options.AllowMount.AddRange(allow);
        var machine = Machine.Open(options, TextWriter.Null);
        var server = ControlServer.Start(options, machine, TextWriter.Null);
        this._servers.Add(server);
        return (machine, server);
    }

    private static async Task<(int Code, string Out, string Err)> CliAsync(params string[] args)
    {
        StringWriter o = new(), e = new();
        var code = await Topwater.Cli.Cli.RunAsync(args, new Io(new StringReader(""), o, e, Terminal: false), CancellationToken.None);
        return (code, o.ToString(), e.ToString());
    }

    /// <summary>
    /// One agent call as <c>topwater mcp</c> makes it: the notes of what the user added, then the command's output.
    /// </summary>
    private static async Task<string> AgentAsync(Machine machine, string command)
    {
        var output = await BashTool.ExecuteAsync(machine.Shell, command);
        return machine.TakeNotes() + output;
    }

    private string Tree()
    {
        var root = Directory.CreateDirectory(this.Host("proj")).FullName;
        File.WriteAllText(Path.Combine(root, "README.md"), "# Proj\n");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "main.c"), "int main;\n");
        File.WriteAllText(this.Host("secret.txt"), "hunter2\n");
        File.CreateSymbolicLink(Path.Combine(root, "link"), this.Host("secret.txt"));
        return root;
    }

    [Fact]
    public async Task CopiesAFolderIntoARunningSessionAndTellsTheAgentAsync()
    {
        var (machine, _) = this.Start();
        var root = this.Tree();
        if (!OperatingSystem.IsWindows())
        {
            Process.Start("mkfifo", Path.Combine(root, "pipe")).WaitForExit();   // Reading it would block forever.
        }

        var (code, stdout, stderr) = await CliAsync("mount", "--session", "s", $"{root}:/home/agent/proj", "--copy");
        Assert.True(code == 0, stderr);
        Assert.Contains("copied", stdout);

        var output = await AgentAsync(machine, "ls -A ~/proj; cat ~/proj/src/main.c; echo more >> ~/proj/README.md");
        Assert.StartsWith("[the user copied a folder from their computer to /home/agent/proj; it is yours to change]\n", output);
        Assert.Contains("README.md\nsrc\n", output);
        Assert.DoesNotContain("link", output);   // A link is skipped, never followed to the file outside.
        Assert.DoesNotContain("pipe", output);
        Assert.Contains("int main;", output);
        Assert.Equal("# Proj\n", File.ReadAllText(Path.Combine(root, "README.md")));   // A copy: the host file is untouched.
        Assert.DoesNotContain("[the user", await AgentAsync(machine, "true"));   // Told once.

        (code, stdout, _) = await CliAsync("mounts", "--session", "s");
        Assert.Equal(0, code);
        Assert.Contains($"/home/agent/proj\ta copy of {root}", stdout);
        (code, _, _) = await CliAsync("unmount", "--session", "s", "/home/agent/proj");
        Assert.Equal(0, code);
        Assert.StartsWith("[the user removed /home/agent/proj]\n", await AgentAsync(machine, "ls ~/proj"));
    }

    [Fact]
    public async Task MountsAFolderReadOnlyStagedOrLiveAsync()
    {
        var (machine, _) = this.Start();
        var root = this.Tree();

        Assert.Equal(0, (await CliAsync("mount", $"{root}:/mnt/ro")).Code);   // The only session; read-only by default.
        var output = await AgentAsync(machine, "cat /mnt/ro/README.md; echo x > /mnt/ro/new.txt");
        Assert.StartsWith("[the user mounted a folder from their computer at /mnt/ro, read-only]\n# Proj\n", output);
        Assert.Contains("Permission denied", output);
        Assert.Contains("local-folder:proj on /mnt/ro", await AgentAsync(machine, "mount"));   // The folder's name, never its host path.
        Assert.DoesNotContain(this._dir, await AgentAsync(machine, "mount"));

        Assert.Equal(0, (await CliAsync("mount", $"{root}:/mnt/staged", "--staged")).Code);
        await AgentAsync(machine, "echo staged > /mnt/staged/new.txt");
        Assert.False(File.Exists(Path.Combine(root, "new.txt")));
        var (code, stdout, stderr) = await CliAsync("changes", "/mnt/staged");
        Assert.Equal("write /mnt/staged/new.txt\n", stdout);
        (code, _, stderr) = await CliAsync("unmount", "/mnt/staged");
        Assert.Equal(1, code);
        Assert.Contains("1 pending changes", stderr);   // Unmounting would lose the agent's work.
        (code, stdout, _) = await CliAsync("changes", "/mnt/staged", "--apply");
        Assert.Equal("applied 1 changes\n", stdout);
        Assert.Equal("staged\n", File.ReadAllText(Path.Combine(root, "new.txt")));
        Assert.Contains("[the user applied 1 of your changes in /mnt/staged", await AgentAsync(machine, "true"));
        Assert.Equal(0, (await CliAsync("unmount", "/mnt/staged")).Code);

        Assert.Equal(0, (await CliAsync("mount", $"{root}:/mnt/live", "--live")).Code);
        await AgentAsync(machine, "echo live > /mnt/live/live.txt");
        Assert.Equal("live\n", File.ReadAllText(Path.Combine(root, "live.txt")));
        Assert.Equal(0, (await CliAsync("unmount", "/mnt/live")).Code);
        await AgentAsync(machine, "echo after > /mnt/live/after.txt");
        Assert.False(File.Exists(Path.Combine(root, "after.txt")));   // Unmounted: nothing reaches the host any more.

        (code, _, stderr) = await CliAsync("mount", $"{root}/README.md:/mnt/one");
        Assert.Equal(1, code);
        Assert.Contains("only a folder can be mounted", stderr);
    }

    [Fact]
    public async Task RefusesSystemFoldersTraversalAndLinksTheAgentPlantedAsync()
    {
        var (machine, _) = this.Start();
        var root = this.Tree();
        foreach (var target in new[] { "/bin", "/usr/lib/x", "/home/agent/../../etc/passwd", "/", "relative/path" })
        {
            var (code, _, stderr) = await CliAsync("mount", $"{root}:{target}", "--copy");
            Assert.Equal(1, code);
            Assert.Contains(target == "relative/path" ? "in full" : "system folders", stderr);
        }

        // The agent points a folder of its own at /usr/bin, hoping a copy goes there, or plants a link inside the target.
        await AgentAsync(machine, "ln -s /usr/bin ~/data; mkdir -p ~/proj; ln -s /etc ~/proj/src");
        var (c1, _, e1) = await CliAsync("mount", $"{root}:/home/agent/data/x", "--copy");
        Assert.Equal(1, c1);
        Assert.Contains("/home/agent/data is a symbolic link in the machine", e1);
        var (c2, _, e2) = await CliAsync("mount", $"{root}:/home/agent/proj", "--copy");
        Assert.Equal(1, c2);
        Assert.Contains("/home/agent/proj/src is a symbolic link in the machine", e2);
        Assert.False(machine.Shell.Fs.Exists("/etc/main.c"));
    }

    [Fact]
    public async Task AllowMountBoundsTheHostPathsEvenThroughLinksAsync()
    {
        var root = this.Tree();
        this.Start("s", root);
        File.CreateSymbolicLink(Path.Combine(root, "escape"), this._dir);   // Inside the allowed folder, pointing out of it.

        Assert.Equal(0, (await CliAsync("mount", $"{root}/src:/mnt/src", "--copy")).Code);
        foreach (var host in new[] { this.Host("secret.txt"), Path.Combine(root, "escape"), Path.Combine(root, "..", "secret.txt"), Path.Combine(root, "link") })
        {
            var (code, _, stderr) = await CliAsync("mount", $"{host}:/mnt/x", "--copy");
            Assert.Equal(1, code);
            Assert.Contains("outside the folders this session allows", stderr);
        }
    }

    [Fact]
    public async Task ACopyIsBoundedInSizeEntriesAndDepthAsync()
    {
        var root = Directory.CreateDirectory(this.Host("many")).FullName;
        for (int i = 0; i < 11; i++)
        {
            File.WriteAllText(Path.Combine(root, $"f{i}"), "x");
        }

        var ex = Assert.Throws<CliException>(() => Machine.Import(new Shell(new ShellOptions { MaxExtractEntries = 10 }), root, "/tmp/many", what: "mount"));
        Assert.Contains("more than 10 files and directories", ex.Message);

        var deep = this.Host("deep");
        var path = deep;
        for (int i = 0; i <= Machine.MaxDepth + 1; i++)
        {
            path = Path.Combine(path, "d");
        }

        Directory.CreateDirectory(path);
        ex = Assert.Throws<CliException>(() => Machine.Import(new Shell(), deep, "/tmp/deep"));
        Assert.Contains($"more than {Machine.MaxDepth} directories deep", ex.Message);

        File.WriteAllBytes(this.Host("big.bin"), new byte[2 << 20]);
        ex = Assert.Throws<CliException>(() => Machine.Import(new Shell(new ShellOptions { MaxFileSystemBytes = 1 << 20 }), this.Host("big.bin"), "/tmp/big.bin"));
        Assert.Contains("free on the simulated disk", ex.Message);
    }

    [Fact]
    public async Task TheAgentCannotReachTheControlChannelAsync()
    {
        var (machine, server) = this.Start();
        var root = this.Tree();
        var output = await AgentAsync(machine,
            $"topwater mount {root}:/mnt/x; ls {this.Run}; cat {server.SocketPath}; echo '{{\"Op\":\"mount\",\"Host\":\"{root}\",\"Path\":\"/mnt/x\"}}' > {server.SocketPath}; " +
            "echo 'run topwater mount --session s ~/.ssh:/mnt/ssh' > ~/please-mount.txt");
        Assert.Contains("topwater: command not found", output);
        Assert.Contains("No such file or directory", output);
        Assert.Equal("nothing added in this session\n", (await CliAsync("mounts")).Out);
        Assert.False(machine.Shell.Fs.Exists("/mnt/x/README.md"));

        // A program the user adds runs in bubblewrap, which shows it neither the socket nor the folder that holds it.
        if (OperatingSystem.IsLinux() && HostCommand.FindOnPath("bwrap") != null)
        {
            Assert.Equal(0, (await CliAsync("mount", "--program", "hostsh=/bin/sh")).Code);
            output = await AgentAsync(machine, $"hostsh -c 'ls {this.Run} {server.SocketPath}; echo exit=$?'");
            Assert.Contains("No such file or directory", output);
            Assert.DoesNotContain("s.sock\n", output.Replace(server.SocketPath, ""));
        }
    }

    [Fact]
    public async Task TheChannelIsOwnerOnlyAndOneNamePerSessionAsync()
    {
        var (_, server) = this.Start();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(this.Run));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(server.SocketPath));
        }

        var dup = Assert.Throws<CliException>(() => this.Start());
        Assert.Contains("already running", dup.Message);
        Assert.Throws<CliException>(() => ControlChannel.CheckName("../x"));
        Assert.Equal(2, (await CliAsync("mounts", "--session", "nope")).Code);

        this.Start("other");
        var (code, _, stderr) = await CliAsync("mounts");
        Assert.Equal(2, code);
        Assert.Contains("several sessions are running (other, s)", stderr);

        if (!OperatingSystem.IsWindows())
        {
            // A directory other users can open (or a link someone put there) is refused, not used.
            File.SetUnixFileMode(this.Run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute | UnixFileMode.OtherRead);
            Assert.Contains("other users can open", Assert.Throws<CliException>(() => this.Start("third")).Message);
            File.SetUnixFileMode(this.Run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ControlChannel.DirectoryOverride = this.Host("linked");
            Directory.CreateSymbolicLink(this.Host("linked"), this.Run);
            Assert.Contains("symbolic link", Assert.Throws<CliException>(() => this.Start("fourth")).Message);
            ControlChannel.DirectoryOverride = this.Run;
        }

        // A client that connects and says nothing doesn't hold the channel.
        ControlServer.ReadTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            using var idle = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await idle.ConnectAsync(new UnixDomainSocketEndPoint(server.SocketPath));
            Assert.Equal(0, (await CliAsync("mounts", "--session", "s")).Code);
        }
        finally
        {
            ControlServer.ReadTimeout = TimeSpan.FromSeconds(10);
        }
    }

    [Fact]
    public async Task AMountWaitsForTheRunningCommandAsync()
    {
        var (machine, _) = this.Start();
        var root = this.Tree();
        var running = Task.Run(() => AgentAsync(machine, "ls /mnt; sleep 1; ls /mnt"));
        await Task.Delay(300);
        var watch = Stopwatch.StartNew();
        Assert.Equal(0, (await CliAsync("mount", $"{root}:/mnt/proj")).Code);
        var first = await running;
        Assert.True(watch.Elapsed > TimeSpan.FromMilliseconds(400), $"mounted after {watch.Elapsed}, during the command");
        Assert.DoesNotContain("proj", first);   // The command saw the machine as it was when it started.
        Assert.StartsWith("[the user mounted", await AgentAsync(machine, "ls /mnt"));
    }

    [Fact]
    public async Task UnmountWhileTheAgentHoldsAFileOpenAsync()
    {
        var (machine, _) = this.Start();
        var root = this.Tree();
        Assert.Equal(0, (await CliAsync("mount", $"{root}:/mnt/proj")).Code);
        await AgentAsync(machine, "exec 3< /mnt/proj/README.md");
        Assert.Equal(0, (await CliAsync("unmount", "/mnt/proj")).Code);
        var output = await AgentAsync(machine, "cat <&3; ls /mnt/proj; echo ok");
        Assert.StartsWith("[the user unmounted /mnt/proj]\n", output);
        Assert.Contains("ok\n", output);   // No crash; the descriptor is gone, as the call that opened it ended.
        Assert.Empty(machine.Shell.Mounts);
    }

    [Fact]
    public async Task DownloadsAUrlOrLetsCurlReachTheSiteAsync()
    {
        var (machine, _) = this.Start();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[4096];
            _ = await stream.ReadAsync(buffer);   // One read holds the short request; its content does not matter.
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nhello\n"u8.ToArray());
        });
        var (code, stdout, stderr) = await CliAsync("mount", "--url", $"http://127.0.0.1:{port}/files/notes.txt", "/home/agent/");
        await serving.WaitAsync(TimeSpan.FromSeconds(30));   // fail, don't hang, if the download never connected
        listener.Stop();
        Assert.True(code == 0, stderr);
        Assert.Equal("downloaded 6 bytes to /home/agent/notes.txt\n", stdout);
        Assert.Contains("hello", await AgentAsync(machine, "cat ~/notes.txt"));

        Assert.Equal(0, (await CliAsync("mount", "--url", "https://example.com/docs", "--live")).Code);
        Assert.Equal(["example.com"], machine.Shell.Web!.Policy.Domains);
        Assert.StartsWith("[the user let curl and wget reach example.com (GET only)]", await AgentAsync(machine, "true"));
        Assert.Contains("example.com", BashTool.DescriptionFor(machine.Shell));
        Assert.Equal(0, (await CliAsync("unmount", "https://example.com/")).Code);
        Assert.Empty(machine.Shell.Web!.Policy.Domains);

        Assert.Equal(1, (await CliAsync("mount", "--url", "file:///etc/passwd", "/tmp/x")).Code);
        Assert.Equal(1, (await CliAsync("mount", "--url", "https://user:pw@example.com/", "/tmp/x")).Code);
    }

    [Fact]
    public async Task AddsAndRemovesAProgramInItsSandboxAsync()
    {
        var (machine, _) = this.Start();
        if (!OperatingSystem.IsLinux() || HostCommand.FindOnPath("bwrap") == null)
        {
            return;
        }

        Assert.Equal(0, (await CliAsync("mount", "--program", "say=echo")).Code);
        Assert.Equal("[the user added the program `say`; run `say --help` to see how to use it]\nhi\n", await AgentAsync(machine, "say hi"));
        Assert.Contains("say\t", (await CliAsync("mounts")).Out);
        Assert.Equal(1, (await CliAsync("mount", "--program", "say=echo")).Code);   // Already added.
        Assert.Equal(1, (await CliAsync("mount", "--program", "../x=echo")).Code);
        Assert.Equal(0, (await CliAsync("unmount", "say")).Code);
        Assert.EndsWith("[exit code 127]", await AgentAsync(machine, "say hi"));   // bash remembered its path, so: No such file or directory.
    }

    [Fact]
    public async Task MountsAnMcpServerOnlyWithToolsThatChangeNothingUnlessTrustedAsync()
    {
        var (machine, server) = this.Start();
        // `topwater mcp` itself is a stdio MCP server whose one tool, bash, has no annotations, so it may change things.
        var dotnet = Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p) == "dotnet" ? p : HostCommand.FindOnPath("dotnet")!;
        var cli = typeof(Machine).Assembly.Location;
        var request = new ControlRequest { Op = "mount", Kind = "mcp", Path = "inner", Args = [dotnet, cli, "mcp"], Unsandboxed = true };
        var refused = await Assert.ThrowsAsync<CliException>(() => server.RunAsync(request, CancellationToken.None));
        Assert.Contains("no tool of inner is marked read-only (bash)", refused.Message);
        Assert.False(machine.Shell.Commands.ContainsKey("inner"));

        var text = await server.RunAsync(new ControlRequest { Op = "mount", Kind = "mcp", Path = "inner", Args = [dotnet, cli, "mcp"], Unsandboxed = true, TrustTools = true }, CancellationToken.None);
        Assert.Equal("mounted inner: 1 tools\n", text);
        var output = await AgentAsync(machine, "inner bash --command 'echo from inside'");
        Assert.StartsWith("[the user added the program `inner` (tools of an MCP server); run `inner` to list them]\n", output);
        Assert.Contains("from inside", output);
        await server.RunAsync(new ControlRequest { Op = "unmount", Path = "inner" }, CancellationToken.None);
        Assert.EndsWith("[exit code 127]", await AgentAsync(machine, "inner bash --command true"));
    }

    [Fact]
    public async Task TheMcpServerShowsTheNoteBeforeItsNextOutputAsync()
    {
        var (machine, _) = this.Start();
        var root = this.Tree();
        Pipe toServer = new(), toClient = new();
        var server = McpServerCommand.Create(machine, toServer.Reader.AsStream(), toClient.Writer.AsStream());
        using var stop = new CancellationTokenSource();
        var running = server.RunAsync(stop.Token);
        var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));
        try
        {
            Assert.Equal(0, (await CliAsync("mount", $"{root}:/mnt/proj")).Code);
            var result = await client.CallToolAsync("bash", new Dictionary<string, object?> { ["command"] = "cat /mnt/proj/README.md" });
            Assert.Equal("[the user mounted a folder from their computer at /mnt/proj, read-only]\n# Proj\n", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        }
        finally
        {
            await client.DisposeAsync();
            stop.Cancel();
            try
            {
                await running;
            }
            catch (OperationCanceledException)
            {
            }

            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task SessionOptionsApplyOnlyToServingCommandsAsync()
    {
        var (code, _, stderr) = await CliAsync("run", "--session", "x", "true");
        Assert.Equal(2, code);
        Assert.Contains("applies only to topwater shell and topwater mcp", stderr);
        Assert.Equal(2, (await CliAsync("mount", "--session", "s", "no-colon")).Code);
        Assert.Contains("--copy", (await CliAsync("mount", "--help")).Out);
    }

    [Fact]
    public async Task TheHttpServersOperatorChangesALiveMachineAuditedAsync()
    {
        var audit = new ConcurrentQueue<string>();
        await using var server = await McpServerTests.Server.StartAsync(o => o.CreateOptions = _ => new ShellOptions
        {
            MaxFileSystemBytes = 32L << 20,
            Audit = new AuditOptions { Sink = audit.Enqueue, IncludeSensitiveData = true },
        });
#pragma warning disable TW019 // experimental
        var machines = server.App.Services.GetRequiredService<TopwaterMachines>();
        Task Mount(TopwaterMachine m, CancellationToken ct) => m.Shell.MountAsync("/mnt/docs", new MemorySource(new Dictionary<string, object?> { ["a.md"] = "# A\n" }, "docs"), MountMode.ReadOnly, ct);
        Assert.False(await machines.ChangeAsync("local", "mount docs /mnt/docs", null, Mount));   // No machine yet: nothing to change.

        await using var client = await server.ClientAsync();
        Assert.Equal("hi\n", McpServerTests.Text(await McpServerTests.RunAsync(client, "echo hi")));
        Assert.False(await machines.ChangeAsync("key:bob", "mount docs /mnt/docs", null, Mount));
        Assert.True(await machines.ChangeAsync("local", "mount docs /mnt/docs", "[the operator mounted the docs at /mnt/docs, read-only]", Mount));
#pragma warning restore TW019
        Assert.Equal("[the operator mounted the docs at /mnt/docs, read-only]\n# A\n", McpServerTests.Text(await McpServerTests.RunAsync(client, "cat /mnt/docs/a.md")));
        Assert.Equal("# A\n", McpServerTests.Text(await McpServerTests.RunAsync(client, "cat /mnt/docs/a.md")));
        Assert.Contains(audit, line => line.Contains("\"host_mount\"") && line.Contains("mount docs /mnt/docs"));
        Assert.Equal(["bash"], (await client.ListToolsAsync()).Select(t => t.Name));   // The model has no way to ask for one.
    }

    [Fact]
    public async Task ReviewFollowUpsAsync()
    {
        var (machine, _) = this.Start();

        // A program never takes a command's place unless the user says so.
        var (code, _, stderr) = await CliAsync("mount", "--program", "ls=ls", "--unsandboxed");
        Assert.Equal(1, code);
        Assert.Contains("--replace", stderr);

        // A live site is https only: the web policy's AllowHttp would open plain http for every site.
        (code, _, stderr) = await CliAsync("mount", "--url", "http://example.com/", "--live");
        Assert.Equal(1, code);
        Assert.Contains("only https sites can be live", stderr);

        // A sandbox option without a program, and two of them together, are refused before anything is sent.
        Assert.Equal(2, (await CliAsync("mount", $"{this.Tree()}:/mnt/x", "--network")).Code);
        Assert.Equal(2, (await CliAsync("mount", "--program", "x=ls", "--network", "--unsandboxed")).Code);
        Assert.Equal(2, (await CliAsync("mount", "--mcp", "x", "--env", "TW_NOT_SET_ANYWHERE", "--", "ls")).Code);

        // A download that the user's host redirects to another, local address is refused.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);   // One read holds the short request.
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: http://localhost:{port}/meta\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        });
        (code, _, stderr) = await CliAsync("mount", "--url", $"http://127.0.0.1:{port}/a", "/home/agent/a");
        await serving.WaitAsync(TimeSpan.FromSeconds(30));   // fail, don't hang, if the download never connected
        listener.Stop();
        Assert.Equal(1, code);
        Assert.Contains("private or local address is refused", stderr);
        Assert.False(machine.Shell.Fs.Exists("/home/agent/a"));

        // The client checks the folder too, before it connects: one other users can open is not trusted.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(this.Run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            (code, _, stderr) = await CliAsync("mounts");
            Assert.Equal(2, code);
            Assert.Contains("other users can open", stderr);
            File.SetUnixFileMode(this.Run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal("$'a\\nb\\e[2J'", ControlChannel.Escape("a\nb\u001b[2J"));
        Assert.Equal("plain name.txt", ControlChannel.Escape("plain name.txt"));
    }

    [Fact]
    public void ThePublicNetworkRulesRefuseThisHostAndEveryNonPublicRange()
    {
        // systemd-resolved: the host asks 127.0.0.53, so the sandbox asks the servers it forwards to.
        var servers = PublicNetwork.Nameservers("nameserver 127.0.0.53\noptions edns0\n", "# from DHCP\nnameserver 192.168.1.1\nnameserver 2001:db8::53\nnameserver 127.0.0.1\n");
        Assert.Equal(["192.168.1.1", "2001:db8::53"], servers.Select(s => s.ToString()));
        Assert.Equal(["9.9.9.9"], PublicNetwork.Nameservers("nameserver 9.9.9.9\n", "").Select(s => s.ToString()));
        Assert.Empty(PublicNetwork.Nameservers("nameserver 127.0.0.53\n", ""));   // No upstream known: no DNS, never the host's loopback.

        var rules = PublicNetwork.Rules(servers, [(IPAddress.Parse("172.17.0.1"), 16), (IPAddress.Parse("203.0.113.7"), 32), (IPAddress.Parse("fe80::1%2"), 64),
            (IPAddress.Parse("::ffff:10.1.2.3"), 120), (IPAddress.Parse("2001:db8:1:2::7"), 64), (IPAddress.Parse("198.51.100.9"), 1)]);
        // A whole on-link prefix: the local network, and the /64 any rotated temporary address or neighbour is in.
        Assert.Contains("ip daddr 172.17.0.0/16 reject", rules);
        Assert.Contains("ip6 daddr 2001:db8:1:2::/64 reject", rules);
        Assert.Contains("ip daddr 10.1.2.0/24 reject", rules);
        Assert.Contains("ip daddr 198.51.100.9 reject", rules);   // A /1 from a VPN would be half the internet: the address alone.
        Assert.DoesNotContain("/1 reject", rules);
        // The host's own addresses come before DNS, so a name server on this host never opens its port 53.
        Assert.True(rules.IndexOf("ip daddr 172.17.0.1 reject", StringComparison.Ordinal) < rules.IndexOf("dport 53 accept", StringComparison.Ordinal));
        Assert.True(rules.IndexOf("dport 53 accept", StringComparison.Ordinal) < rules.IndexOf("172.17.0.0/16", StringComparison.Ordinal));
        Assert.Contains("ip daddr 192.168.1.1 udp dport 53 accept", rules);   // DNS to the upstream server, port 53 only.
        Assert.Contains("ip daddr 192.168.1.1 tcp dport 53 accept", rules);
        Assert.Contains("ip6 daddr 2001:db8::53 udp dport 53 accept", rules);
        Assert.DoesNotContain("192.168.1.1 accept", rules);
        Assert.Contains("ip daddr 203.0.113.7 reject", rules);   // Even a public address of this host.
        Assert.Contains("ip daddr 172.17.0.1 reject", rules);
        Assert.Contains("ip6 daddr fe80::1 reject", rules);
        Assert.Contains("ip daddr 10.1.2.3 reject", rules);
        foreach (var range in new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "169.254.0.0/16", "127.0.0.0/8", "0.0.0.0/8", "224.0.0.0/3", "::1/128", "fc00::/7", "fe80::/10", "::ffff:0:0/96" })
        {
            Assert.Contains(range, rules);
        }

        Assert.True(rules.IndexOf("dport 53 accept", StringComparison.Ordinal) < rules.IndexOf("10.0.0.0/8", StringComparison.Ordinal));
        Assert.True(rules.IndexOf("oifname \"lo\" accept", StringComparison.Ordinal) < rules.IndexOf("reject", StringComparison.Ordinal));
    }

    [Fact]
    public void TheStatLayoutMatchesEachPlatform()
    {
        // Intel Macs: plain lstat fills the old struct, where offset 16 is st_gid, so the 64-bit-inode symbol is used.
        Assert.Equal(("lstat$INODE64", 16), HostPosix.StatLayout(mac: true, System.Runtime.InteropServices.Architecture.X64));
        Assert.Equal(("lstat", 16), HostPosix.StatLayout(mac: true, System.Runtime.InteropServices.Architecture.Arm64));
        Assert.Equal(("lstat", 28), HostPosix.StatLayout(mac: false, System.Runtime.InteropServices.Architecture.X64));
        Assert.Equal(("lstat", 24), HostPosix.StatLayout(mac: false, System.Runtime.InteropServices.Architecture.Arm64));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            Assert.Equal(HostPosix.EffectiveUserId, HostPosix.Owner(this._dir));
        }
    }

    [Fact]
    public async Task TheSessionChecksEnvNamesAndQuotesArrowsInChangesAsync()
    {
        var (machine, server) = this.Start();
        var refused = await Assert.ThrowsAsync<CliException>(() => server.RunAsync(
            new ControlRequest { Op = "mount", Kind = "program", Path = "x", Host = "/bin/true", Env = new() { ["A=B"] = "c" } }, CancellationToken.None));
        Assert.Contains("a variable name is", refused.Message);

        var root = this.Tree();
        Assert.Equal(0, (await CliAsync("mount", $"{root}:/mnt/s", "--staged")).Code);
        Assert.EndsWith("]\n(no output)", await AgentAsync(machine, "echo x > '/mnt/s/a -> b'"));
        var (_, stdout, _) = await CliAsync("changes", "/mnt/s");
        Assert.Equal("write $'/mnt/s/a -> b'\n", stdout);
    }

    [Fact]
    public async Task ANetworkedProgramCannotReachTheLocalNetworkAsync()
    {
        if (!OperatingSystem.IsLinux() || HostCommand.FindOnPath("bwrap") == null || HostCommand.FindOnPath("pasta") == null)
        {
            return;
        }

        var (machine, _) = this.Start();
        Assert.Equal(0, (await CliAsync("mount", "--program", "py=/usr/bin/python3", "--network")).Code);
        // A router, a printer, a NAS, the cloud metadata service: refused at once, not timed out.
        var script = "import socket\nfor a in ['192.168.1.1', '10.0.0.1', '172.16.0.1', '169.254.169.254', '100.64.0.1']:\n" +
            "  s = socket.socket(); s.settimeout(3)\n  try:\n    s.connect((a, 80)); print('reached', a)\n  except OSError as e:\n    print('refused', a, e.errno)\n";
        machine.Shell.Fs.WriteAllBytes("/home/agent/lan.py", System.Text.Encoding.UTF8.GetBytes(script));
        var output = await AgentAsync(machine, "cd ~ && py lan.py");
        Assert.DoesNotContain("reached", output);
        Assert.Equal(5, output.Split("refused").Length - 1);
    }
}

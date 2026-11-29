// Copyright (c) Grant Miller. Licensed under the MIT License.

using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Topwater;

// Builds round 4's machine in C# from the spec that benchmarks/bench/tasks_desc.py prints, and writes the two tool
// descriptions (old and preview.9), VFS.md and SKILL.md to benchmarks/fixtures/desc_ab.json.
// Usage: dotnet run --project benchmarks/descgen -- SPEC.json OUT.json
var spec = JsonNode.Parse(File.ReadAllText(args[0]))!.AsObject();
var shell = new Shell();
foreach (var m in spec["mounts"]!.AsArray())
{
    await shell.MountAsync(m!["path"]!.GetValue<string>(), new MirageLike(m["id"]!.GetValue<string>()),
        new MountOptions { Mode = MountMode.ReadOnly, Description = m["description"]!.GetValue<string>() });
}

foreach (var p in spec["programs"]!.AsArray())
{
    var tools = new List<ToolSpec>();
    foreach (var t in p!["tools"]!.AsArray())
    {
        tools.Add(new ToolSpec(t!["name"]!.GetValue<string>(), t["description"]!.GetValue<string>(), JsonSerializer.Deserialize<JsonElement>(t["schema"]!.ToJsonString())));
    }

    shell.RegisterTools(p["name"]!.GetValue<string>(), tools, (_, _, _) => Task.FromResult(new ToolResult("")), p["description"]!.GetValue<string>());
}

var vfs = shell.VfsMarkdown();
var skill = shell.SkillMarkdown();
shell.Fs.WriteAllText("/VFS.md", vfs);
shell.Fs.WriteAllText("/SKILL.md", skill);
var output = new JsonObject
{
    ["path_only"] = BashTool.Description,
    ["described"] = BashTool.DescriptionFor(shell),
    ["vfs_md"] = vfs,
    ["skill_md"] = skill,
    ["spec"] = spec.DeepClone(),
};
File.WriteAllText(args[1], output.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");

/// <summary>A read-only in-memory source that reports itself as a Mirage source, as a MirageSource mount would.</summary>
internal sealed class MirageLike(string id) : IMountSource
{
    private readonly MemorySource _inner = new(id: id);

    public string Type => "mirage";

    public string Id => this._inner.Id;

    public MountCapabilities Capabilities => MountCapabilities.None;

    public Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken) => this._inner.ListAsync(path, maxEntries, cancellationToken);

    public Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken) => this._inner.StatAsync(path, cancellationToken);

    public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken) => this._inner.ReadAsync(path, maxBytes, cancellationToken);
}

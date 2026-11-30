# Microsoft Purview sensitivity labels as Topwater labels

.NET only, experimental (`TW015`). Topwater maps Microsoft Purview sensitivity labels to Topwater
[labels](../labels.md): a SharePoint or OneDrive file labelled Confidential becomes private in the machine, so the agent
can read it, grep it and write reports from it, but no command can send it to a public endpoint. You give one map,
from your tenant's label ids to Topwater labels:

```csharp
using Microsoft.Agents.AI;
using Topwater;
using Topwater.AI;
using Topwater.Connectors;

var shell = new Shell(new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.Enforce } });
shell.AllowWeb(new WebPolicy { Domains = ["api.example.com"], Methods = ["GET", "POST"] });

var sharePoint = new GraphSource(GetGraphTokenAsync, new GraphOptions
{
    Site = "https://contoso.sharepoint.com/sites/Team",
    SensitivityLabels = new Dictionary<string, DataLabel>
    {
        // Your tenant's label ids (Get-Label | ft Name, Guid). A label you leave out makes its files private.
        ["fa781fdf-68c8-43ec-ae08-c4813deb2144"] = default,           // General: may leave the machine
        ["5feba255-812e-446a-ac59-a7044ef827b5"] = DataLabel.Private, // Confidential: may not
    },
});
await shell.MountAsync("/mnt/sp", sharePoint, new MountOptions());

AIAgent agent = chatClient.AsAIAgent(instructions: "You help the team with its documents.", tools: [shell.AsAIFunction()]);
```

Now `cat /mnt/sp/Documents/Budget.xlsx | curl --data-binary @- https://api.example.com/x` is refused when Budget.xlsx
is labelled Confidential (`Blocked by the web policy: data from /mnt/sp/Documents/Budget.xlsx is private, ...`), while
the same command on an unlabelled or General file goes through. With Agent Framework's own shell tool, pass the same
shell to `TopwaterShellExecutor` instead (see [integrations](../integrations.md#microsoft-agent-framework)).

The ids are experimental API: add `TW001;TW006;TW015` to `<NoWarn>` in your project file.

## What happens

- **When.** Only when the shell tracks labels (`LabelMode.Enforce` or `DryRun`) and `SensitivityLabels` is set. The first
  time a file's content is read, Graph is asked for its labels with one `POST .../extractSensitivityLabels`
  ([driveItem: extractSensitivityLabels](https://learn.microsoft.com/graph/api/driveitem-extractsensitivitylabels),
  Graph v1.0, permission `Files.Read.All`), right after the content is downloaded and before the content reaches the
  machine. Listing a folder asks nothing.
- **Which files.** Files in a document library with the extensions SharePoint extracts labels from: Word (`.doc`,
  `.docx`, `.docm`, `.dot`, `.dotx`, `.dotm`), Excel (`.xls`, `.xlt`, `.xla`, `.xlc`, `.xlm`, `.xlw`, `.xlsx`, `.xltx`,
  `.xlsm`, `.xltm`, `.xlam`, `.xlsb`), PowerPoint (`.ppt`, `.pot`, `.pps`, `.ppa`, `.pptx`, `.ppsx`, `.ppsxm`, `.potx`,
  `.ppam`, `.pptm`, `.potm`, `.ppsm`) and `.pdf`, and any file whose content is one of these (an Office Open XML
  package, an older Office file or a PDF), since a renamed document keeps its label inside it. Other files and list
  items keep the mount's label without a request.
- **The label.** The join of the mapped labels of every label Graph names, joined with the mount's `MountOptions.Label`:
  it can raise a file's label, never lower it. A file with no sensitivity label keeps the mount's label; mount with
  `Label = DataLabel.Private` if unlabelled files should be private too.
- **Fail closed.** A label id not in the map, an error (including `423 Locked`, which Graph sends for double key
  encrypted files), an answer that isn't the documented shape, an answer over 64 KB, or no answer within 10 seconds
  gives the file `LabelOptions.DefaultLabel` (private unless you change it). The file stays readable. Why is reported
  to `ShellOptions.OnHostError` (an unmapped label by its id, so you can add it); the agent sees nothing of it.
- **Cached** per path and content (a SHA-256 of the bytes just read), so reading the file again after a refresh or in a
  fork asks again only if its content changed. Office and PDF files keep their sensitivity label inside them, so a
  relabel changes the content.
- **Where it goes.** The label is the file's like any other: copies, pipes, archives, snapshots and forks carry it, and
  every sink checks it ([labels](../labels.md#how-labels-move)). Editing a private file inside a staged mount that
  accepts only public data is refused, as for any private data; set `MountOptions.Accepts = DataLabel.Private` to let
  the agent edit Confidential files in place.

## What it isn't

- Not a compliance control, and not Microsoft's. It reads the labels your tenant already applies and makes them
  Topwater labels; it doesn't apply, change or remove labels in SharePoint, and it doesn't run Purview DLP.
- Names, sizes and times of labelled files keep the mount's label, so `ls` shows them. Only content is labelled.
- A recording keeps the content it read but not the label lookups: a replay gives files the mount's label only.
- The content and the label are two requests. If someone relabels the file between them, the content gets the newer
  label (the lookup comes second).
- Tested against the request and answer shapes Microsoft Learn documents (`{"value": {"labels": [{"sensitivityLabelId":
  ...}]}}`, a bare `{"labels": [...]}` is taken too), through a fake Graph (`tests/Topwater.Tests/SensitivityLabelTests.cs`).
  It has not been run against a real tenant yet.

## Other sources

Any mount source can label its files the same way by implementing `ILabeledSource`
(`LabelAsync(path, entry, content, ct)`), asked for each file's label with the content just read, before the content
reaches the machine; throwing makes the file `LabelOptions.DefaultLabel`. See [labels](../labels.md#sources).

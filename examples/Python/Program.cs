// Copyright (c) Grant Miller. Licensed under the MIT License.

// python3 in the machine (Topwater.Python): CPython in WebAssembly over the machine's files, with no host access or
// network. Runs offline; the first run compiles the interpreter (seconds), later runs reuse the cache folder.
//
//   dotnet run --project examples/Python
using System;
using System.IO;
using System.Threading.Tasks;
using Topwater;
using Topwater.Python;

var shell = new Shell().RegisterPython(new PythonOptions
{
    CacheDirectory = Path.Combine(Path.GetTempPath(), "topwater-python-example-cache"),
});

// What an agent typically does: write data with bash, process it with Python, read the result with bash.
await Show("printf 'region,amount\\nnorth,120\\nsouth,80\\nnorth,30\\n' > /tmp/sales.csv");
await Show("""
    python3 -c '
    import csv, json, collections
    totals = collections.Counter()
    for row in csv.DictReader(open("/tmp/sales.csv")):
        totals[row["region"]] += int(row["amount"])
    json.dump(totals, open("/tmp/totals.json", "w"), indent=2)
    print("wrote", len(totals), "regions")'
    """);
await Show("cat /tmp/totals.json");

// What it can't do: the host's files, processes and the network are not there.
await Show($"python3 -c 'open(\"{typeof(Shell).Assembly.Location}\")' 2>&1 | tail -1");
await Show("python3 -c 'import subprocess; subprocess.run([\"ls\"])' 2>&1 | tail -1");
await Show("python3 -c 'import urllib.request; urllib.request.urlopen(\"https://example.com\")' 2>&1 | tail -1");

async Task Show(string command)
{
    Console.WriteLine("$ " + command.Trim());
    Console.WriteLine((await shell.RunAsync(command)).ToToolOutput());
}

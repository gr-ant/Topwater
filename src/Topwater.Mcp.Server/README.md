# Topwater.Mcp.Server

Serve [Topwater](https://github.com/gr-ant/Topwater) machines to MCP clients over Streamable HTTP from an ASP.NET Core
app. Each caller gets one private simulated Linux machine with a `bash` tool: an interpreter in the server's process
with its own file system, so no command starts a process or touches a file on the server. Experimental (`TW004`).

```csharp
using Topwater.Mcp.Server;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTopwaterMcpServer(o =>
{
    o.Authentication = TopwaterAuthentication.ApiKey;   // or None (loopback only, the default) or Host (Entra ID)
    o.ApiKeys["alice"] = "<SHA-256 of alice's key, in hex>";
    o.Store = new FileShellStore("/var/lib/topwater");  // optional: machines survive eviction and restarts
});
var app = builder.Build();
app.MapTopwaterMcp();   // POST /mcp
app.Run();
```

- One machine per caller (`local`, an API key's name, or an Entra user's tenant and object id), shared by all of that
  caller's conversations. Without authentication the server answers on loopback only and checks `Host` and `Origin`.
- Caps on machines, calls and memory; idle machines are saved and dropped; refusals come back as tool results the
  model can act on.
- `ConfigureMachine` registers your commands, mounts and web access on each machine, with the user who called.
- `TopwaterMachines` (experimental, `TW019`) changes one caller's running machine from your own operator endpoint:
  mount a folder or copy files in between its calls, audited, with a note for the model.

See [docs/mcp-server.md](https://github.com/gr-ant/Topwater/blob/main/docs/mcp-server.md) for the modes, limits,
memory budget, store and what the model sees.

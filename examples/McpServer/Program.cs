// Copyright (c) Grant Miller. Licensed under the MIT License.

// A standalone Topwater MCP server: one private simulated machine per caller, over Streamable HTTP at /mcp.
//
//   dotnet run --project examples/McpServer                      (no authentication: http://localhost:5000/mcp only)
//
// Settings come from appsettings.json or Topwater__ environment variables (docs/mcp-server.md), for example:
//
//   Topwater__Authentication=ApiKey
//   Topwater__ApiKeys__alice=<SHA-256 of alice's key, in hex>      printf %s "$KEY" | sha256sum
//   Topwater__StoreDirectory=/var/lib/topwater                      saved machines, kept 24 hours
//   ASPNETCORE_URLS=http://+:8080                                    (refused without authentication)
//
// It registers no commands, mounts or web access, so its machines reach nothing outside the process.
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Topwater;
using Topwater.Mcp.Server;

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("Topwater");

builder.Services.AddTopwaterMcpServer(options =>
{
    // Authentication, ApiKeys, AllowedOrigins, MaxMachines, IdleTimeout, MemoryBudgetBytes, ... by name.
    settings.Bind(options);
    if (settings["StoreDirectory"] is { Length: > 0 } directory)
    {
        options.Store = new FileShellStore(directory);
    }
});

var app = builder.Build();
app.MapTopwaterMcp();
app.Run();

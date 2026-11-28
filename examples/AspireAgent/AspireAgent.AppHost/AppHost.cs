// Copyright (c) Grant Miller. Licensed under the MIT License.

// Starts the agent under Aspire, which sends its spans, metrics and logs to the dashboard.
using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var agent = builder.AddDotnetProject("agent", "../AspireAgent/AspireAgent.csproj");

// With OPENAI_API_KEY set the agent uses a real model. The key goes over as a secret parameter, which the dashboard masks.
if (!string.IsNullOrEmpty(builder.Configuration["OPENAI_API_KEY"]))
{
    agent.WithEnvironment("OPENAI_API_KEY", builder.AddParameterFromConfiguration("openai-api-key", "OPENAI_API_KEY", secret: true));
}

builder.Build().Run();

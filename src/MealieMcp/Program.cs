using MealieMcp;
using MealieMcp.Mealie;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// stdout carries the MCP protocol; every log line must go to stderr instead.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton(MealieOptions.FromEnvironment());
// MealieClient sets a timeout per request (60 seconds, longer for AI imports and PDFs), so the client itself has none.
builder.Services.AddHttpClient<MealieClient>(http => http.Timeout = Timeout.InfiniteTimeSpan);

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();

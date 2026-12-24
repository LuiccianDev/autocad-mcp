using System;
using AutoCAD.Gateway.Contracts;
using AutoCAD.McpServer.Server;
using AutoCAD.McpServer.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

ToolMode toolMode;
OutputFormat outputFormat;
try
{
    toolMode = ToolModeParser.FromEnvironment();
    outputFormat = OutputFormatParser.FromEnvironment();
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var builder = Host.CreateApplicationBuilder(args);

// Required for STDIO MCP servers: clear console logging providers
// to protect JSON-RPC framing on stdout.
builder.Logging.ClearProviders();

builder.Services.AddHttpClient<IAutoCADGatewayClient, AutoCADGatewayClient>(client =>
{
    client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
    client.MaxResponseContentBufferSize = GatewayProtocol.MaxBodyBytes;
}).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
{
    UseProxy = false,
    AllowAutoRedirect = false,
    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
});

builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new()
    {
        Name = "AutoCAD_AI_Context_Server",
        Version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "3.0.0"
    };
})
.WithStdioServerTransport()
.WithConfiguredAutoCADTools(toolMode, outputFormat);

var host = builder.Build();
await host.RunAsync();
return 0;

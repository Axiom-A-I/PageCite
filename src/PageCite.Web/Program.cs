using System.Text.Json.Serialization;
using PageCite.Web;
using PageCite.Web.Endpoints;
using PageCite.Web.Mcp;
using Scalar.AspNetCore;

// stdio mode: run as a local MCP server for Claude Desktop / Claude Code.
if (args.Contains("--stdio"))
{
    var host = Host.CreateApplicationBuilder(args.Where(a => a != "--stdio").ToArray());
    host.Configuration.AddDotEnvFiles();
    host.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace); // stdout is the protocol channel
    host.Services.AddPageCiteFromConfiguration(host.Configuration);
    host.Services.AddMcpServer().WithStdioServerTransport().WithTools<RagTools>();
    await host.Build().RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddDotEnvFiles();

// Work packs and scanned contracts are often well over Kestrel's 30 MB default.
var maxUploadBytes = builder.Configuration.GetValue("PageCite:MaxUploadMegabytes", 100L) * 1024 * 1024;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxUploadBytes);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = maxUploadBytes);

builder.Services.AddPageCiteFromConfiguration(builder.Configuration);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<RagTools>();

var app = builder.Build();
app.Logger.LogInformation("PageCite vector store: {Store}", app.Services.GetRequiredService<PageCite.Application.Abstractions.IVectorStore>().GetType().Name);
var ai = Composition.OpenAIOptions(app.Configuration);
var chatEndpoint = string.IsNullOrWhiteSpace(ai.BaseUrl) ? "api.openai.com" : ai.BaseUrl;
var embeddingEndpoint = string.IsNullOrWhiteSpace(ai.EmbeddingBaseUrl) ? chatEndpoint : ai.EmbeddingBaseUrl;
app.Logger.LogInformation("PageCite chat: {Model} at {Endpoint}", ai.ChatModel, chatEndpoint);
app.Logger.LogInformation("PageCite embeddings: {Model} at {Endpoint}", ai.EmbeddingModel, embeddingEndpoint);
var needsKey = (chatEndpoint.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(ai.ApiKey))
    || (embeddingEndpoint.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(ai.EmbeddingApiKey ?? ai.ApiKey));
if (needsKey)
{
    app.Logger.LogWarning("OpenAI is configured but no key is set. Add OPENAI_API_KEY to .env.local (see .env.example).");
}

app.UseExceptionHandler();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapOpenApi();
app.MapScalarApiReference("/docs");
app.MapGet("/health", () => TypedResults.Ok(new { status = "ok" })).ExcludeFromDescription();
app.MapRagEndpoints();
app.MapMcp("/mcp");

await app.RunAsync();

/// <summary>Entry point, public for WebApplicationFactory.</summary>
public partial class Program;

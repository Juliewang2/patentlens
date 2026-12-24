using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using PatentLens.Api;
using PatentLens.Api.Data;
using PatentLens.Api.Mcp;
using PatentLens.Api.Search;
using PatentLens.Api.Security;

// Usage: PatentLens.Api [serve|migrate|eval] [--Key=Value ...]
var mode = args.FirstOrDefault(a => !a.StartsWith('-') && !a.Contains('=')) ?? "serve";
var builder = WebApplication.CreateBuilder(args.Where(a => a != mode).ToArray());
var config = builder.Configuration;

builder.Services.AddSingleton(_ =>
    new NpgsqlDataSourceBuilder(config.GetConnectionString("App")
        ?? throw new InvalidOperationException("ConnectionStrings:App is not set.")).Build());
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<IEmbedder>(sp =>
{
    var dims = config.GetValue("Embedding:Dimensions", 384);
    return config["Embedding:Provider"]?.ToLowerInvariant() switch
    {
        "ollama" => new OllamaEmbedder(
            new HttpClient { BaseAddress = new Uri(config["Embedding:OllamaUrl"] ?? "http://localhost:11434"), Timeout = TimeSpan.FromSeconds(60) },
            config["Embedding:OllamaModel"] ?? "nomic-embed-text", dims),
        _ => new HashingEmbedder(dims),
    };
});
builder.Services.AddSingleton(new Chunker(config.GetValue("Search:ChunkChars", 600)));
builder.Services.AddSingleton(sp => new HybridSearch(sp.GetRequiredService<IEmbedder>(), config.GetValue("Search:Candidates", 20)));
builder.Services.AddSingleton<Ingestor>();
builder.Services.AddSingleton<Seeder>();
builder.Services.AddSingleton<Migrator>();
builder.Services.AddSingleton<Evaluator>();
builder.Services.AddSingleton(new ApiKeyStore(config["Auth:ApiKeys"]));
builder.Services.AddSingleton<IToolCallAudit, PostgresToolCallAudit>();
builder.Services.AddSingleton<IMcpTool, SearchDocumentsTool>();
builder.Services.AddSingleton<IMcpTool, GetDocumentTool>();
builder.Services.AddSingleton<IMcpTool, TrademarkConflictTool>();
builder.Services.AddSingleton<IMcpTool, PortfolioSummaryTool>();
builder.Services.AddSingleton<McpServer>();

var app = builder.Build();

switch (mode)
{
    case "migrate":
        await app.Services.GetRequiredService<Migrator>().RunAsync();
        if (config.GetValue("Database:Seed", true))
        {
            await using var adminDs = NpgsqlDataSource.Create(config.GetConnectionString("Admin")!);
            await app.Services.GetRequiredService<Seeder>()
                .SeedAsync(new Db(adminDs), Path.Combine(AppContext.BaseDirectory, "seed", "documents.json"));
        }
        return 0;

    case "eval":
        var queries = config["Eval:Queries"] ?? Path.Combine(AppContext.BaseDirectory, "seed", "eval-queries.json");
        Console.WriteLine(await app.Services.GetRequiredService<Evaluator>().RunAsync(queries));
        return 0;

    case "serve":
        break;

    default:
        Console.Error.WriteLine($"Unknown mode '{mode}'. Use serve, migrate or eval.");
        return 2;
}

if (app.Services.GetRequiredService<ApiKeyStore>().Count == 0)
    app.Logger.LogWarning("Auth:ApiKeys is empty: every /api and /mcp request will be rejected.");

app.UseTenantAuth();

// Kubernetes probes: liveness = process up; readiness = database reachable.
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/readyz", async (Db db, CancellationToken ct) =>
    await db.PingAsync(ct) ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503));

// MCP endpoint (Streamable HTTP transport, JSON responses only).
app.MapPost("/mcp", async (HttpContext http, McpServer mcp, CancellationToken ct) =>
{
    JsonNode? message;
    try
    {
        message = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct);
    }
    catch (JsonException)
    {
        return Results.Json(McpServer.Error(null, -32700, "Parse error"), statusCode: 400);
    }

    var response = await mcp.HandleAsync(message, new ToolContext(http.Tenant()), ct);
    return response is null ? Results.Accepted() : Results.Json(response);
});
app.MapGet("/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed)); // no server-initiated stream

app.MapRestApi();
app.Run();
return 0;

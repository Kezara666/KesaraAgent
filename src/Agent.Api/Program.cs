using Agent.Api.Auditing;
using Agent.Api.Auth;
using Agent.Api.Endpoints;
using Agent.Api.Workers;
using Agent.Core.Agent;
using Agent.Core.Approvals;
using Agent.Core.Devices;
using Agent.Core.Memory;
using Agent.Core.Sandbox;
using Agent.Core.Security;
using Agent.Core.Shell;
using Agent.Core.Skills;
using Agent.Core.Tasks;
using Agent.Core.ToolForge;
using Agent.Core.Tools;
using Agent.Core.Web;
using Agent.Core.Workflows;
using Agent.Core.Workspace;
using Agent.Infrastructure;
using Agent.Infrastructure.Devices;
using Agent.Infrastructure.Llm;
using Agent.Infrastructure.Mcp;
using Agent.Infrastructure.Persistence;
using Agent.Infrastructure.Shell;
using Agent.Infrastructure.Voice;
using Agent.Infrastructure.Web;
using Agent.Sandbox;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

var database = new DatabaseOptions
{
    Provider = builder.Configuration["Agent:Database:Provider"] ?? DatabaseOptions.SqliteProvider,
    ConnectionString = builder.Configuration["Agent:Database:ConnectionString"]
        ?? $"Data Source={builder.Configuration["Agent:DatabasePath"] ?? "agent.db"}",
};
var workspaceRoot = builder.Configuration["Agent:WorkspaceRoot"] ?? "workspace";
var providerOptions = builder.Configuration.GetSection("Agent:Providers").Get<List<ProviderOptions>>() ?? [];
var profileOptions = builder.Configuration.GetSection("Agent:ModelProfiles").Get<List<ModelProfileOptions>>() ?? [];
var toolsRoot = builder.Configuration["Agent:Tools:Root"] ?? "tools";
builder.Services.AddAgentInfrastructure(
    database,
    workspaceRoot,
    providerOptions,
    profileOptions,
    toolsRoot,
    builder.Configuration["Agent:ModelSelectionPath"]
        ?? Path.Combine(builder.Environment.ContentRootPath, "data", "model-selection.json"));

// Agent commands and scripts run on this computer, in the workspace folder. Changes still wait for approval unless the
// owner turns on Auto. Docker is used only to test generated tools (ToolForge), which never run on the host.
var toolTestImage = builder.Configuration["Agent:Sandbox:ToolTestImage"] ?? "mcr.microsoft.com/dotnet/sdk:10.0-alpine";
builder.Services.AddSingleton<ISandboxRunner>(_ => new DockerSandboxRunner(new HashSet<string>(StringComparer.Ordinal) { toolTestImage }));
builder.Services.AddSingleton<IShellRunner>(_ => new HostShellRunner(Path.GetFullPath(workspaceRoot)));
// Tools for plans: the configured MCP servers, plus the sandboxed test runner for generated tools.
// Only tools declared in configuration are offered to the planner (FR-9.13).
var mcpServers = builder.Configuration.GetSection("Agent:McpServers").Get<List<McpServerOptions>>() ?? [];
var mcpGateway = await McpToolGateway.ConnectAsync(mcpServers, CancellationToken.None);
builder.Services.AddSingleton(mcpGateway);

// One registry over every tool source: the built-in workspace tools and the configured MCP servers.
// The planner, workflows, and the agent loop all see the same tools.
builder.Services.AddSingleton<IToolProvider>(mcpGateway);
builder.Services.AddSingleton<IToolProvider, WorkspaceToolProvider>();
builder.Services.AddSingleton<IToolProvider, WorkspaceRunToolProvider>();
builder.Services.AddSingleton<IToolProvider, GeneralToolProvider>();
// Lasting memory (.agent/MEMORY.md, .agent/USER.md) and saved skills (.agent/skills/) in the workspace (FR-11.1, FR-11.2).
builder.Services.AddSingleton<MemoryStore>();
builder.Services.AddSingleton<SkillLibrary>();
builder.Services.AddSingleton<IToolProvider, MemoryToolProvider>();
builder.Services.AddSingleton<IToolProvider, SkillToolProvider>();
// Web pages are fetched with redirects off and a short timeout. The fetcher itself refuses local addresses.
builder.Services.AddSingleton<IWebFetcher>(_ => new HttpWebFetcher(new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
})
{
    Timeout = TimeSpan.FromSeconds(15),
}));
builder.Services.AddSingleton<ToolRegistry>();
builder.Services.AddSingleton<IToolCatalog>(provider => provider.GetRequiredService<ToolRegistry>());
builder.Services.AddSingleton<IToolListing>(provider => provider.GetRequiredService<ToolRegistry>());
builder.Services.AddSingleton<IToolInvoker>(provider => provider.GetRequiredService<ToolRegistry>());
// Step limits per run: Agent:Steps:Approval (default 6) and Agent:Steps:Auto (default 20), each 1 to 200.
builder.Services.AddSingleton(AgentStepLimits.From(
    builder.Configuration["Agent:Steps:Approval"],
    builder.Configuration["Agent:Steps:Auto"]));
builder.Services.AddSingleton<AgentLoop>();
builder.Services.AddSingleton<LoginSessions>();
// Google voice for replies. The key comes from GEMINI_API_KEY and never leaves the server.
// "live" (default) reads through a Live session, which has high free-tier limits. "tts" uses the speech model,
// which is limited to a few requests per day on the free tier.
var speechKeyVariable = builder.Configuration["Agent:Voice:ApiKeyVariable"] ?? "GEMINI_API_KEY";
if (string.Equals(builder.Configuration["Agent:Speech:Engine"], "tts", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<ISpeechEngine>(new GeminiSpeechClient(
        new HttpClient
        {
            BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/", UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(60),
        },
        speechKeyVariable,
        builder.Configuration["Agent:Speech:Model"] ?? "gemini-3.1-flash-tts-preview",
        builder.Configuration["Agent:Speech:Voice"] ?? "Zephyr"));
}
else
{
    builder.Services.AddSingleton<ISpeechEngine>(new LiveReadAloud(
        speechKeyVariable,
        builder.Configuration["Agent:Speech:LiveModel"] ?? "gemini-2.5-flash-native-audio-preview-12-2025"));
}
builder.Services.AddSingleton<LoginAttemptLimiter>();
builder.Services.AddSingleton<AgentToolActions>();
builder.Services.AddSingleton<CheckpointRestoreActions>();
builder.Services.AddSingleton<IToolTestRunner>(provider => new SandboxToolTestRunner(
    provider.GetRequiredService<ISandboxRunner>(),
    toolTestImage,
    Path.Combine(Directory.GetCurrentDirectory(), "tools", "staging")));
builder.Services.AddSingleton<WorkflowRunner>();
builder.Services.AddSingleton<WorkflowService>();
builder.Services.AddSingleton<ToolForgeService>();
builder.Services.AddSingleton<ApprovalDecisionRouter>();

// Devices. Each device is reached over HTTP with a short timeout. Nothing reaches a device except through the command
// service, which applies the safety tier and approval rules.
builder.Services.AddSingleton<IDeviceTransport>(_ => new HttpDeviceTransport(new HttpClient { Timeout = TimeSpan.FromSeconds(5) }));
builder.Services.AddSingleton<DeviceCommandService>();

builder.Services.AddAgentHeadless(
    builder.Configuration["Agent:Notifications:NtfyBaseUrl"],
    builder.Configuration["Agent:Notifications:NtfyTopic"]);
builder.Services.AddWindowsService();
builder.Services.AddHostedService<SchedulerWorker>();

// Traces and metrics for every request, LLM call, and database call. Export is switched on by
// OTEL_EXPORTER_OTLP_ENDPOINT, so tests and offline runs send nothing anywhere.
var otel = builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("kesara-agent-api"))
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation())
    .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddRuntimeInstrumentation());

if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
{
    otel.UseOtlpExporter();
}

builder.Services.AddAuthentication(ApiTokenAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(ApiTokenAuthenticationHandler.SchemeName, _ => { });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(ApiPolicies.Read, policy => policy.RequireClaim(ApiTokenAuthenticationHandler.ScopeClaimType, ApiScopes.Read, ApiScopes.Act, ApiScopes.Admin))
    .AddPolicy(ApiPolicies.Act, policy => policy.RequireClaim(ApiTokenAuthenticationHandler.ScopeClaimType, ApiScopes.Act, ApiScopes.Admin))
    .AddPolicy(ApiPolicies.Admin, policy => policy.RequireClaim(ApiTokenAuthenticationHandler.ScopeClaimType, ApiScopes.Admin));

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddHostedService<TaskWorker>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AgentDbContext>>();
    await DatabaseInitializer.EnsureSchemaAsync(factory, CancellationToken.None);
}

app.UseExceptionHandler();
app.UseAuthentication();
app.UseMiddleware<ApiAuditMiddleware>();
app.UseAuthorization();

app.MapOpenApi();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/openapi/v1.json", "Agent API v1");
    options.RoutePrefix = "docs";
});

app.MapGet("/health/live", () => Results.Ok(new { status = "live" })).AllowAnonymous();

app.MapGet("/health/ready", async (TaskService service, CancellationToken cancellationToken) =>
    await service.IsStoreAvailableAsync(cancellationToken)
        ? Results.Ok(new { status = "ready" })
        : Results.Problem(title: "Store unavailable", statusCode: StatusCodes.Status503ServiceUnavailable))
    .AllowAnonymous();

app.MapTaskEndpoints();
app.MapWorkspaceEndpoints();
app.MapApprovalEndpoints();
app.MapWorkflowEndpoints();
app.MapToolEndpoints();
app.MapDeviceEndpoints();
app.MapAuditEndpoints();
app.MapScheduleEndpoints();
app.MapTokenEndpoints();
app.MapModelEndpoints();
app.MapAuthEndpoints();
app.MapVoiceEndpoints();
app.UseWebSockets();

// The built web app is served from the same address as the API, so one tunnel reaches both.
// The files are public because they hold no secrets. Every /api route still needs the API token.
var webRoot = Path.GetFullPath(
    builder.Configuration["Agent:WebRoot"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "..", "..", "apps", "web", "dist", "web", "browser"));
if (Directory.Exists(webRoot))
{
    var webFiles = new PhysicalFileProvider(webRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webFiles });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = webFiles });
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = webFiles });
}

app.Run();

// Exposed for the integration tests in Agent.Api.Tests.
public partial class Program { }

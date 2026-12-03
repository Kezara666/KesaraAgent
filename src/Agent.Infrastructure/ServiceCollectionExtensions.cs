using Agent.Core.Approvals;
using Agent.Core.Audit;
using Agent.Core.Devices;
using Agent.Core.Governance;
using Agent.Core.Llm;
using Agent.Core.Ports;
using Agent.Core.Security;
using Agent.Core.Tasks;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;
using Agent.Core.Workspace;
using Agent.Infrastructure.Devices;
using Agent.Infrastructure.Llm;
using Agent.Infrastructure.Persistence;
using Agent.Infrastructure.Queue;
using Agent.Infrastructure.ToolForge;
using Agent.Infrastructure.Workspace;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Agent.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the core services with their adapters: SQLite, in-process queue, local workspace,
    /// process shell, and the LLM router over the configured providers and profiles.
    /// </summary>
    public static IServiceCollection AddAgentInfrastructure(
        this IServiceCollection services,
        DatabaseOptions database,
        string workspaceRoot,
        IReadOnlyList<ProviderOptions> providerOptions,
        IReadOnlyList<ModelProfileOptions> profileOptions,
        string toolsRoot = "tools",
        string modelSelectionPath = "data/model-selection.json")
    {
        services.AddDbContextFactory<AgentDbContext>(options =>
        {
            if (database.IsPostgres)
            {
                options.UseNpgsql(database.ConnectionString);
            }
            else
            {
                options.UseSqlite(database.ConnectionString);
            }
        });

        services.AddSingleton<ITaskStore, EfTaskStore>();
        services.AddSingleton<ITaskDispatcher, ChannelTaskDispatcher>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<TaskCancellations>();
        services.AddSingleton(_ => new TaskRunGate());
        services.AddSingleton<TaskService>();
        services.AddSingleton<TaskProcessor>();

        services.AddSingleton<IUsageLedger, EfUsageLedger>();
        // The profiles are built once. The router, the model picker API, and the chat header all read this list.
        var profiles = BuildProfiles(profileOptions, providerOptions);
        services.AddSingleton<IReadOnlyList<ModelProfile>>(profiles);
        services.AddSingleton(new UnmeteredProviders(UnmeteredProviderIds(providerOptions)));
        services.AddSingleton<IModelSelection>(new FileModelSelection(modelSelectionPath));
        services.AddSingleton<IModelCapabilities>(serviceProvider => new ProviderModelCapabilities(
            new OllamaModelCapabilities(
                providerOptions,
                option => new HttpClient
                {
                    BaseAddress = new Uri(OllamaRoot(option.BaseUrl) + "/", UriKind.Absolute),
                    Timeout = TimeSpan.FromSeconds(15),
                }),
            serviceProvider.GetRequiredService<IModelCatalog>()));
        services.AddSingleton<IModelCatalog>(serviceProvider => new OpenAiModelCatalog(
            providerOptions,
            option => new HttpClient
            {
                BaseAddress = new Uri(option.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute),
                Timeout = TimeSpan.FromSeconds(15),
            },
            serviceProvider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ILlmClient>(serviceProvider => new LlmRouter(
            profiles,
            BuildProviders(providerOptions),
            serviceProvider.GetRequiredService<IUsageLedger>(),
            serviceProvider.GetRequiredService<TimeProvider>(),
            serviceProvider.GetService<IQuotaAlerts>(),
            selection: serviceProvider.GetRequiredService<IModelSelection>(),
            capabilities: serviceProvider.GetRequiredService<IModelCapabilities>(),
            unmeteredProviders: UnmeteredProviderIds(providerOptions)));

        services.AddSingleton<IWorkspaceFileSystem>(_ => new LocalWorkspaceFileSystem(workspaceRoot));
        services.AddSingleton<IWorkspaceCheckpoints>(_ => new GitWorkspaceCheckpoints(Path.GetFullPath(workspaceRoot)));
        services.AddSingleton<WorkspaceService>();

        services.AddSingleton<IAuditLog, EfAuditLog>();
        services.AddSingleton<IApiTokenStore, EfApiTokenStore>();
        services.AddSingleton<IApprovalStore, EfApprovalStore>();
        services.AddSingleton<GovernedCommandService>();

        services.AddSingleton<IWorkflowStore, EfWorkflowStore>();
        services.AddSingleton<IDeviceStore, EfDeviceStore>();
        services.AddSingleton<IDeviceVault, DataProtectionDeviceVault>();
        services.AddSingleton<IToolCompiler, RoslynToolCompiler>();
        services.AddSingleton<IToolRepository>(_ => new FileToolRepository(Path.GetFullPath(toolsRoot)));
        services.AddSingleton<IToolHistory>(_ => new GitToolHistory(Directory.GetCurrentDirectory()));
        services.AddSingleton(_ => new PromotedToolIndex(toolsRoot));
        services.AddSingleton<IToolGenerator, LlmToolGenerator>();

        return services;
    }

    /// <summary>The server address without the OpenAI-compatible /v1 suffix. Ollama's own API (/api/show) lives there.</summary>
    private static string OllamaRoot(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.EndsWith("/v1", StringComparison.Ordinal) ? trimmed[..^3] : trimmed;
    }

    /// <summary>Providers that need no API key, such as a local Ollama server. They cost nothing, so they have no daily budget.</summary>
    private static HashSet<string> UnmeteredProviderIds(IReadOnlyList<ProviderOptions> providers) =>
        providers.Where(provider => string.IsNullOrEmpty(provider.ApiKeyVariable))
            .Select(provider => provider.Id)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Configured profiles in order, with the offline profile always last so the system never stops.</summary>
    public static List<ModelProfile> BuildProfiles(IReadOnlyList<ModelProfileOptions> options, IReadOnlyList<ProviderOptions> providers)
    {
        var unmetered = UnmeteredProviderIds(providers);
        var profiles = options.Select(profile => new ModelProfile(
                profile.Id,
                profile.ProviderId,
                profile.Model,
                profile.SupportsToolCalling,
                profile.ContextTokens,
                profile.DailyTokenBudget
                    ?? (unmetered.Contains(profile.ProviderId) ? long.MaxValue : ModelProfileOptions.HostedDailyTokenBudget),
                profile.Enabled,
                profile.MaxAttempts))
            .ToList();

        profiles.Add(new ModelProfile(
            Id: OfflineModelProvider.Id,
            ProviderId: OfflineModelProvider.Id,
            Model: OfflineModelProvider.Id,
            SupportsToolCalling: true,
            ContextTokens: 1_000_000,
            DailyTokenBudget: long.MaxValue,
            Enabled: true));

        return profiles;
    }

    private static List<IModelProvider> BuildProviders(IReadOnlyList<ProviderOptions> options)
    {
        var providers = new List<IModelProvider> { new OfflineModelProvider() };

        foreach (var option in options)
        {
            if (option.Kind == "gradio")
            {
                var space = new HttpClient
                {
                    BaseAddress = new Uri(option.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute),
                    Timeout = option.ResolveTimeout(),
                };
                providers.Add(new GradioChatProvider(option.Id, space, option.ApiKeyVariable));
                continue;
            }

            var http = new HttpClient
            {
                BaseAddress = new Uri(option.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute),
                Timeout = option.ResolveTimeout(),
            };
            // Free ngrok tunnels answer API calls with an HTML warning page unless this header is sent.
            http.DefaultRequestHeaders.TryAddWithoutValidation("ngrok-skip-browser-warning", "true");
            providers.Add(new OpenAiCompatibleProvider(
                option.Id,
                http,
                option.ApiKeyVariable,
                option.MaxOutputTokens ?? OpenAiCompatibleProvider.DefaultMaxOutputTokens));
        }

        return providers;
    }
}

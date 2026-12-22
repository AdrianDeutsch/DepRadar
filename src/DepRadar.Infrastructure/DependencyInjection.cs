using System.Net;
using DepRadar.Application.Abstractions;
using DepRadar.Application.History;
using DepRadar.Application.Risk;
using DepRadar.Infrastructure.Ai;
using DepRadar.Infrastructure.External.Cargo;
using DepRadar.Infrastructure.External.DepsDev;
using DepRadar.Infrastructure.External.Exploits;
using DepRadar.Infrastructure.External.GitHub;
using DepRadar.Infrastructure.External.Go;
using DepRadar.Infrastructure.External.Npm;
using DepRadar.Infrastructure.External.NuGet;
using DepRadar.Infrastructure.External.Osv;
using DepRadar.Infrastructure.External.PyPi;
using DepRadar.Infrastructure.Notifications;
using DepRadar.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pgvector.EntityFrameworkCore;

namespace DepRadar.Infrastructure;

/// <summary>
/// Composition root for the infrastructure layer.
/// </summary>
/// <remarks>
/// The <see cref="DepRadarDbContext"/> itself is registered by the host
/// (via the Aspire <c>AddNpgsqlDbContext</c> integration) or by the integration
/// test fixture, so the connection string, health checks and telemetry are owned
/// where the runtime lives. This method wires everything that depends on it.
/// </remarks>
public static class DependencyInjection
{
    private const string DefaultDepsDevBaseUrl = "https://api.deps.dev/";
    private const string DefaultNuGetBaseUrl = "https://api.nuget.org/";
    private const string DefaultOsvBaseUrl = "https://api.osv.dev/";
    private const string DefaultAnthropicModel = "claude-sonnet-4-6";
    private const string UserAgent = "DepRadar/0.4 (+https://github.com/AdrianDeutsch/DepRadar)";

    /// <summary>Registers persistence adapters and the resilient external API clients.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="depsDevBaseUrl">Base URL of the deps.dev API (overridable for tests).</param>
    /// <param name="nuGetBaseUrl">Base URL of the NuGet V3 API (overridable for tests).</param>
    /// <param name="osvBaseUrl">Base URL of the OSV.dev API (overridable for tests).</param>
    /// <param name="anthropicApiKey">Anthropic API key; when set, the live Claude advisor is used.</param>
    /// <param name="anthropicModel">Anthropic model id (defaults to a current Claude model).</param>
    /// <param name="gitHubToken">GitHub token (optional) to raise the repo-health API rate limit.</param>
    /// <param name="slackWebhookUrl">Slack incoming-webhook URL (optional) for drift alerts.</param>
    /// <param name="gitHubAlertRepo">GitHub <c>owner/name</c> (optional) to open drift-alert issues in.</param>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        string? depsDevBaseUrl = null,
        string? nuGetBaseUrl = null,
        string? osvBaseUrl = null,
        string? anthropicApiKey = null,
        string? anthropicModel = null,
        string? gitHubToken = null,
        string? slackWebhookUrl = null,
        string? gitHubAlertRepo = null)
    {
        // Caches external API responses (NuGet/OSV/deps.dev) so repeated scans don't
        // burn quota; an idempotent re-scan hits the cache, not the network.
        services.AddHybridCache();

        services.AddScoped<IPackageRepository, PackageRepository>();
        services.AddScoped<IScanRepository, ScanRepository>();
        services.AddScoped<IGraphRepository, GraphRepository>();
        services.AddScoped<IRiskRepository, RiskRepository>();
        services.AddScoped<IChangelogRepository, ChangelogRepository>();
        services.AddScoped<IScanSnapshotRepository, ScanSnapshotRepository>();
        services.AddScoped<IChangelogIndexer, ChangelogIndexer>();
        services.AddScoped<IRepositoryHealthEnricher, RepositoryHealthEnricher>();
        services.AddScoped<IDependencyGraphResolver, DependencyGraphResolver>();
        services.AddScoped<INuGetScanner, NuGetScanner>();
        services.AddSingleton<IEmbeddingGenerator, HashingEmbeddingGenerator>();
        services.AddScoped<IUnitOfWork>(provider => provider.GetRequiredService<DepRadarDbContext>());

        AddLanguageModel(services, anthropicApiKey, anthropicModel);
        AddDriftNotifier(services, slackWebhookUrl, gitHubToken, gitHubAlertRepo);

        services.AddHttpClient<IPackageMetadataSource, DepsDevPackageMetadataSource>(client =>
            {
                client.BaseAddress = new Uri(depsDevBaseUrl ?? DefaultDepsDevBaseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            // Bundled retry + circuit breaker + total/attempt timeout + rate limiter.
            // Every external call goes through this — no naive HttpClient usage.
            .AddStandardResilienceHandler();

        services.AddHttpClient<NuGetClient>(client =>
            {
                client.BaseAddress = new Uri(nuGetBaseUrl ?? DefaultNuGetBaseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            // The registration API is gzip-only (registration5-gz-semver2).
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
            .AddStandardResilienceHandler();

        services.AddHttpClient<OsvVulnerabilitySource>(client =>
            {
                client.BaseAddress = new Uri(osvBaseUrl ?? DefaultOsvBaseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        // Every ecosystem's advisories flow through the exploit-intelligence decorator,
        // so "has a CVE" becomes "is actually being exploited" (EPSS + CISA KEV).
        services.AddScoped<IVulnerabilitySource>(provider => new ExploitAwareVulnerabilitySource(
            provider.GetRequiredService<OsvVulnerabilitySource>(),
            provider.GetRequiredService<IExploitIntelligenceSource>()));

        services.AddHttpClient<FirstEpssClient>(client =>
            {
                client.BaseAddress = new Uri("https://api.first.org/");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddHttpClient<CisaKevClient>(client =>
            {
                client.BaseAddress = new Uri("https://www.cisa.gov/");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddScoped<IExploitIntelligenceSource, EpssKevExploitIntelligenceSource>();

        // npm ecosystem (registry + OSV with ecosystem=npm), surfaced via INpmScanner.
        services.AddHttpClient<NpmRegistryClient>(client =>
            {
                client.BaseAddress = new Uri("https://registry.npmjs.org/");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddHttpClient<NpmVulnerabilitySource>(client =>
            {
                client.BaseAddress = new Uri(osvBaseUrl ?? DefaultOsvBaseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddScoped<NpmDependencyGraphResolver>();
        services.AddScoped<INpmScanner, NpmScanner>();

        // Cargo ecosystem (crates.io + OSV with ecosystem=crates.io), surfaced via ICargoScanner.
        services.AddHttpClient<CargoRegistryClient>(client =>
            {
                client.BaseAddress = new Uri("https://crates.io/");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddHttpClient<CargoVulnerabilitySource>(client =>
            {
                client.BaseAddress = new Uri(osvBaseUrl ?? DefaultOsvBaseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddScoped<CargoDependencyGraphResolver>();
        services.AddScoped<ICargoScanner, CargoScanner>();

        // Go ecosystem (module proxy + OSV with ecosystem=Go), surfaced via IGoScanner.
        services.AddHttpClient<GoProxyClient>(client =>
            {
                client.BaseAddress = new Uri("https://proxy.golang.org/");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddHttpClient<GoVulnerabilitySource>(client =>
            {
                client.BaseAddress = new Uri(osvBaseUrl ?? DefaultOsvBaseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddScoped<GoDependencyGraphResolver>();
        services.AddScoped<IGoScanner, GoScanner>();

        // PyPI ecosystem (JSON API + OSV with ecosystem=PyPI), surfaced via IPyPiScanner.
        services.AddHttpClient<PyPiRegistryClient>(client =>
            {
                client.BaseAddress = new Uri("https://pypi.org/");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddHttpClient<PyPiVulnerabilitySource>(client =>
            {
                client.BaseAddress = new Uri(osvBaseUrl ?? DefaultOsvBaseUrl);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .AddStandardResilienceHandler();
        services.AddScoped<PyPiDependencyGraphResolver>();
        services.AddScoped<IPyPiScanner, PyPiScanner>();

        services.AddHttpClient<IRepositoryHealthSource, GitHubRepositoryHealthSource>(client =>
            {
                client.BaseAddress = new Uri("https://api.github.com/");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
                if (!string.IsNullOrWhiteSpace(gitHubToken))
                {
                    client.DefaultRequestHeaders.Authorization = new("Bearer", gitHubToken);
                }
            })
            .AddStandardResilienceHandler();

        AddPullRequestOpener(services, gitHubToken);

        return services;
    }

    /// <summary>Wires the GitHub PR opener when a token is configured, else a no-op.</summary>
    private static void AddPullRequestOpener(IServiceCollection services, string? gitHubToken)
    {
        if (string.IsNullOrWhiteSpace(gitHubToken))
        {
            services.AddScoped<IPullRequestOpener, NullPullRequestOpener>();
            return;
        }

        services.AddHttpClient<IPullRequestOpener, GitHubPullRequestOpener>(client =>
            {
                client.BaseAddress = new Uri("https://api.github.com/");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
                client.DefaultRequestHeaders.Authorization = new("Bearer", gitHubToken);
            })
            .AddStandardResilienceHandler();
    }

    /// <summary>
    /// Registers the <see cref="DepRadarDbContext"/> against PostgreSQL with the
    /// pgvector type mapping enabled. Used by the hosts; the connection string is
    /// supplied by Aspire. (Tests register the context themselves.)
    /// </summary>
    public static IServiceCollection AddDepRadarDbContext(this IServiceCollection services, string? connectionString)
    {
        services.AddDbContext<DepRadarDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.UseVector();
                npgsql.EnableRetryOnFailure();
            }));

        return services;
    }

    // Wires Claude when an API key is present; otherwise a null model so the upgrade
    // advisor falls back to a deterministic templated narrative (works keyless).
    /// <summary>
    /// Composes the configured drift channels (Slack webhook, GitHub issues). With none
    /// configured it falls back to a no-op notifier — alerting stays opt-in.
    /// </summary>
    private static void AddDriftNotifier(IServiceCollection services, string? slackWebhookUrl, string? gitHubToken, string? gitHubAlertRepo)
    {
        var hasSlack = !string.IsNullOrWhiteSpace(slackWebhookUrl);
        var hasGitHub = !string.IsNullOrWhiteSpace(gitHubAlertRepo);

        if (hasSlack)
        {
            services.AddHttpClient<SlackDriftNotifier>(client => client.BaseAddress = new Uri(slackWebhookUrl!))
                .AddStandardResilienceHandler();
            services.AddHttpClient<SlackDigestNotifier>(client => client.BaseAddress = new Uri(slackWebhookUrl!))
                .AddStandardResilienceHandler();
            services.AddScoped<IDigestNotifier>(provider => provider.GetRequiredService<SlackDigestNotifier>());
        }
        else
        {
            services.AddScoped<IDigestNotifier, NullDigestNotifier>();
        }

        if (hasGitHub)
        {
            services.AddSingleton(new GitHubAlertOptions(gitHubAlertRepo!));
            services.AddHttpClient<GitHubIssueDriftNotifier>(client =>
                {
                    client.BaseAddress = new Uri("https://api.github.com/");
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("DepRadar");
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                    client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
                    if (!string.IsNullOrWhiteSpace(gitHubToken))
                    {
                        client.DefaultRequestHeaders.Authorization = new("Bearer", gitHubToken);
                    }
                })
                .AddStandardResilienceHandler();
        }

        services.AddScoped<IDriftNotifier>(provider =>
        {
            var channels = new List<IDriftNotifier>();
            if (hasSlack)
            {
                channels.Add(provider.GetRequiredService<SlackDriftNotifier>());
            }

            if (hasGitHub)
            {
                channels.Add(provider.GetRequiredService<GitHubIssueDriftNotifier>());
            }

            return channels.Count switch
            {
                0 => new NullDriftNotifier(),
                1 => channels[0],
                _ => new CompositeDriftNotifier(channels),
            };
        });
    }

    private static void AddLanguageModel(IServiceCollection services, string? apiKey, string? model)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            services.AddSingleton<ILanguageModel, NullLanguageModel>();
            return;
        }

        services.AddSingleton(new AnthropicOptions(string.IsNullOrWhiteSpace(model) ? DefaultAnthropicModel : model));
        services.AddHttpClient<ILanguageModel, AnthropicLanguageModel>(client =>
            {
                client.BaseAddress = new Uri("https://api.anthropic.com/");
                client.DefaultRequestHeaders.Add("x-api-key", apiKey);
                client.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
            })
            .AddStandardResilienceHandler();
    }
}

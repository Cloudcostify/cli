using CostEstimationCli.Configuration;
using CostEstimationCli.Repositories;
using CostEstimationCli.Services;
using CostEstimationCli.Services.Providers;
using CostEstimationCli.Services.Sanitization;
using CostEstimationCli.UI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CostEstimationCli;

class Program
{
    static async Task<int> Main(string[] args)
    {
        try
        {
            var cliArgs = ParseArguments(args);

            string? currencyOverride;
            try
            {
                currencyOverride = CurrencyCode.FromArgs(args);
            }
            catch (ArgumentException ex)
            {
                ConsoleRenderer.RenderError("Invalid currency", ex.Message, "Use a three-letter ISO-4217 code, for example --currency DKK.");
                return 1;
            }

            var configuration = BuildConfiguration(currencyOverride);

            // Fail fast on an API URL that may not be used (HTTPS only, no embedded credentials), before any output
            // or work. ApiRepository enforces the same rule on every request.
            var estimationSettings = configuration.GetSection(CostEstimationSettings.SectionName).Get<CostEstimationSettings>()
                ?? new CostEstimationSettings();
            try
            {
                ApiEndpoint.Validate(estimationSettings.BaseUrl, estimationSettings.AllowInsecureLoopbackHttp);
            }
            catch (ApiEndpoint.InvalidApiUrlException ex)
            {
                ConsoleRenderer.RenderError("Invalid API URL", ex.Message);
                return 1;
            }

            var pulumiSettings = configuration.GetSection(PulumiSettings.SectionName);
            var isDemoMode = string.Equals(pulumiSettings["DemoMode"], "true", StringComparison.OrdinalIgnoreCase);

            var services = new ServiceCollection();
            ConfigureServices(services, configuration, isDemoMode);
            var serviceProvider = services.BuildServiceProvider();

            var logger = serviceProvider.GetRequiredService<ILogger<Program>>();

            // ── Feature 4: Load in-repository config (.saasfactory-cost.json) ──
            var configLoader = serviceProvider.GetRequiredService<LocalProjectConfigLoader>();
            var localConfig  = await configLoader.LoadAsync(cliArgs.WorkingDirectory);

            // Resolve effective budget: CLI flag > local config > null
            var effectiveBudget = cliArgs.Budget
                ?? localConfig?.Budget?.MonthlyLimit;

            // Collect ignore lists from local config
            IReadOnlyList<string>? ignoreTypes = localConfig?.Ignore?.ResourceTypes?.Count > 0
                ? localConfig.Ignore.ResourceTypes
                : null;
            IReadOnlyList<string>? ignoreNames = localConfig?.Ignore?.ResourceNames?.Count > 0
                ? localConfig.Ignore.ResourceNames
                : null;

            // Detect or select provider (before showing UI, so we can pass it to RenderHeader)
            var detectionService = serviceProvider.GetRequiredService<ProviderDetectionService>();
            IInfrastructureProvider? provider;

            if (cliArgs.Provider != null)
            {
                provider = detectionService.GetProviderByName(cliArgs.Provider);
                if (provider == null)
                {
                    ConsoleRenderer.RenderError(
                        "Unknown Provider",
                        $"'{cliArgs.Provider}' is not a recognised provider.",
                        "Available providers:  pulumi  bicep  cdk");
                    return 1;
                }
            }
            else if (isDemoMode)
            {
                provider = detectionService.GetProviderByName("Pulumi")!;
            }
            else
            {
                provider = await detectionService.DetectProviderAsync();
                if (provider == null)
                {
                    ConsoleRenderer.RenderError(
                        "No Provider Detected",
                        "Could not detect an IaC provider in the current directory.",
                        "Supported:  Pulumi (Pulumi.yaml)  ·  Azure Bicep (*.bicep)  ·  AWS CDK (cdk.out/ or cdk.json)\n" +
                        "Use --provider <name> to specify manually.");
                    return 1;
                }
            }

            // Render the premium header + environment card
            ConsoleRenderer.RenderHeader(configuration, provider);

            // ── Feature 3: Wire up DeltaCalculationService ─────────────────────
            var apiRepo       = serviceProvider.GetRequiredService<IApiRepository>();
            var costEstLogger = serviceProvider.GetRequiredService<ILogger<CostEstimationService>>();
            var deltaLogger   = serviceProvider.GetRequiredService<ILogger<DeltaCalculationService>>();
            var deltaService  = new DeltaCalculationService(apiRepo, deltaLogger);
            var costEstimationService = new CostEstimationService(
                provider, apiRepo, costEstLogger, deltaService);

            // Run estimation behind a premium live spinner
            var costEstimate = await ConsoleRenderer.ExecuteWithStatusAsync(
                $"Running cost estimation with {provider.DisplayName}…",
                async updateStatus =>
                {
                    if (isDemoMode && provider.Name == "Pulumi")
                        updateStatus("Loading sample data from demo files…");
                    else
                        updateStatus($"Extracting {provider.Name} resources…");

                    await Task.Delay(300);

                    updateStatus("Sending payload to Cloudcostify API…");
                    var result = await costEstimationService.EstimateCostAsync(
                        ignoreTypes, ignoreNames);

                    updateStatus("Receiving cost estimate…");
                    await Task.Delay(150);

                    return result;
                });

            // A budget from the config file is only meaningful in its own currency.
            if (cliArgs.Budget is null
                && localConfig?.Budget is { } configuredBudget
                && !string.IsNullOrWhiteSpace(costEstimate.currency)
                && !string.Equals(configuredBudget.Currency, costEstimate.currency, StringComparison.OrdinalIgnoreCase))
            {
                ConsoleRenderer.RenderError(
                    "Budget currency mismatch",
                    $"The configured budget is in {configuredBudget.Currency} but the estimate is in {costEstimate.currency}.",
                    "Set the budget currency in the config file to match, or request the same currency with --currency.");
                return ExitPolicy.Error;
            }

            ConsoleRenderer.RenderResults(costEstimate, effectiveBudget);

            // ── Feature 1: GitHub Actions modern file-based outputs ────────────
            var isGitHubActions = string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentVariables.GITHUB_ACTIONS),
                "true", StringComparison.OrdinalIgnoreCase);

            var githubEnvFile    = Environment.GetEnvironmentVariable(EnvironmentVariables.GITHUB_ENV);
            var githubOutputFile = Environment.GetEnvironmentVariable(EnvironmentVariables.GITHUB_OUTPUT);

            if (!string.IsNullOrEmpty(githubEnvFile) || !string.IsNullOrEmpty(githubOutputFile))
            {
                // budget_exceeded is true only when a limit is configured AND the estimate exceeds it;
                // when no budget is set the output is always "false" so downstream steps can branch safely.
                var budgetExceeded    = effectiveBudget.HasValue &&
                                        costEstimate.aggregateCosts.PerMonth > effectiveBudget.Value;
                var budgetExceededStr = budgetExceeded ? "true" : "false";

                if (!string.IsNullOrEmpty(githubEnvFile))
                    await File.AppendAllTextAsync(githubEnvFile, $"BUDGET_EXCEEDED={budgetExceededStr}\n");

                if (!string.IsNullOrEmpty(githubOutputFile))
                    await File.AppendAllTextAsync(githubOutputFile, $"budget_exceeded={budgetExceededStr}\n");

                logger.LogInformation(
                    "GitHub Actions outputs written: budget_exceeded={Exceeded} " +
                    "(${Actual:N2}/mo vs ${Limit} limit).",
                    budgetExceededStr,
                    costEstimate.aggregateCosts.PerMonth,
                    effectiveBudget.HasValue ? $"{effectiveBudget.Value:N2}" : "none");
            }

            // ── Feature 2: Markdown report ────────────────────────────────────
            var markdownPath = cliArgs.MarkdownOutputPath;

            // Auto-generate a report when running inside a GitHub Actions PR context
            // and no explicit path was provided — write to a default location.
            if (string.IsNullOrEmpty(markdownPath) && isGitHubActions)
            {
                var eventName = Environment.GetEnvironmentVariable(EnvironmentVariables.GITHUB_EVENT_NAME);
                if (string.Equals(eventName, "pull_request", StringComparison.OrdinalIgnoreCase))
                    markdownPath = "cloudcostify-report.md";
            }

            if (!string.IsNullOrEmpty(markdownPath))
            {
                var markdownGenerator = new MarkdownReportGenerator();
                var markdownContent   = markdownGenerator.Generate(costEstimate, effectiveBudget);

                await File.WriteAllTextAsync(markdownPath, markdownContent);
                logger.LogInformation("Markdown report written to {Path}", markdownPath);
            }

            // ── Machine-readable JSON report and opt-in CI exit policy ─────────
            var ciOptions = CiOptions.Parse(args);

            if (!string.IsNullOrEmpty(ciOptions.JsonOutputPath))
            {
                var jsonReport = new JsonReportGenerator().Generate(costEstimate, provider.Name, effectiveBudget);
                await File.WriteAllTextAsync(ciOptions.JsonOutputPath, jsonReport);
                logger.LogInformation("JSON report written to {Path}", ciOptions.JsonOutputPath);
            }

            var exitCode = ExitPolicy.Evaluate(costEstimate, effectiveBudget, ciOptions);
            if (exitCode == ExitPolicy.BudgetExceededExitCode)
                logger.LogWarning("Failing the run: the monthly estimate exceeds the budget (--fail-on-budget).");
            else if (exitCode == ExitPolicy.UnsupportedExitCode)
                logger.LogWarning("Failing the run: some resources could not be priced (--fail-on-unsupported).");
            else
                logger.LogInformation("Cost estimation completed successfully");

            return exitCode;
        }
        catch (PulumiExportException ex)
        {
            ConsoleRenderer.RenderError($"Pulumi export failed ({ex.ErrorCode})", ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            ConsoleRenderer.RenderError("Unexpected Error", ex.Message, ex.ToString());
            return 1;
        }
    }


    private static IConfiguration BuildConfiguration(string? currencyOverride = null)
    {
        var builder = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);

        // Local development settings (demo mode, local API, no API key) apply only when explicitly requested,
        // e.g. by `dotnet run` through Properties/launchSettings.json. They are never published or packed.
        if (string.Equals(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase))
            builder.AddJsonFile("appsettings.Development.json", optional: true, reloadOnChange: true);

        // Always add environment variables; they override JSON settings in both
        // CI/CD (TF_BUILD, GITHUB_ACTIONS) and local development.
        builder.AddEnvironmentVariables();

        var config = builder.Build();

        // Map well-known environment variables to typed configuration paths
        var inMemorySettings = new Dictionary<string, string?>();

        var baseUrl = Environment.GetEnvironmentVariable(EnvironmentVariables.CLOUDCOSTIFY_BASE_URL);
        if (!string.IsNullOrEmpty(baseUrl))
            inMemorySettings[$"{CostEstimationSettings.SectionName}:BaseUrl"] = baseUrl;

        // Currency precedence: --currency flag, then CLOUDCOSTIFY_CURRENCY, then configuration.
        var currency = currencyOverride
            ?? CurrencyCode.Normalize(Environment.GetEnvironmentVariable(EnvironmentVariables.CLOUDCOSTIFY_CURRENCY));
        if (currency is not null)
            inMemorySettings[$"{CostEstimationSettings.SectionName}:Currency"] = currency;

        var apiKey = Environment.GetEnvironmentVariable(EnvironmentVariables.CLOUDCOSTIFY_API_KEY);
        if (!string.IsNullOrEmpty(apiKey))
            inMemorySettings[$"{CostEstimationSettings.SectionName}:ApiKey"] = apiKey;

        var stackName = Environment.GetEnvironmentVariable(EnvironmentVariables.CLOUDCOSTIFY_PULUMI_PROJECT_STACK_NAME);
        if (!string.IsNullOrEmpty(stackName))
            inMemorySettings[$"{PulumiSettings.SectionName}:StackName"] = stackName;

        var projectPath = Environment.GetEnvironmentVariable(EnvironmentVariables.CLOUDCOSTIFY_PULUMI_PROJECT_DIRECTORY_PATH);
        if (!string.IsNullOrEmpty(projectPath))
            inMemorySettings[$"{PulumiSettings.SectionName}:ProjectDirectoryPath"] = projectPath;

        var projectName = Environment.GetEnvironmentVariable(EnvironmentVariables.PULUMI_PROJECT_NAME);
        if (!string.IsNullOrEmpty(projectName))
            inMemorySettings[$"{PulumiSettings.SectionName}:ProjectName"] = projectName;

        if (inMemorySettings.Count > 0)
        {
            builder.AddInMemoryCollection(inMemorySettings);
            config = builder.Build();
        }

        return config;
    }

    private static (string? Provider, string? WorkingDirectory, decimal? Budget, string? MarkdownOutputPath)
        ParseArguments(string[] args)
    {
        string? provider         = null;
        string? workingDir       = null;
        decimal? budget          = null;
        string? markdownOutPath  = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--provider" && i + 1 < args.Length)
            {
                provider = args[i + 1];
                i++;
            }
            else if (args[i] == "--directory" && i + 1 < args.Length)
            {
                workingDir = args[i + 1];
                i++;
            }
            else if (args[i] == "--budget" && i + 1 < args.Length)
            {
                if (decimal.TryParse(args[i + 1], System.Globalization.NumberStyles.Number,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    budget = parsed;
                i++;
            }
            else if (args[i] == "--out-markdown" && i + 1 < args.Length)
            {
                markdownOutPath = args[i + 1];
                i++;
            }
            else if (args[i] == "--help" || args[i] == "-h")
            {
                ConsoleRenderer.RenderHelp();
                Environment.Exit(0);
            }
        }

        return (provider, workingDir, budget, markdownOutPath);
    }

    internal static void ConfigureServices(IServiceCollection services, IConfiguration configuration, bool isDemoMode)
    {
        services.AddLogging(builder =>
        {
            builder.AddConfiguration(configuration.GetSection("Logging"));
            builder.AddConsole();
        });

        services.Configure<CostEstimationSettings>(configuration.GetSection(CostEstimationSettings.SectionName));
        services.Configure<PulumiSettings>(configuration.GetSection(PulumiSettings.SectionName));

        services.AddTransient<IPulumiStackExporter, PulumiCliStackExporter>();
        services.AddTransient<PulumiProvider>();
        services.AddTransient<BicepProvider>();
        services.AddTransient<CdkProvider>();

        services.AddTransient<IEnumerable<IInfrastructureProvider>>(sp => new IInfrastructureProvider[]
        {
            sp.GetRequiredService<PulumiProvider>(),
            sp.GetRequiredService<BicepProvider>(),
            sp.GetRequiredService<CdkProvider>()
        });

        services.AddTransient<ProviderDetectionService>();
        services.AddTransient<LocalProjectConfigLoader>();

        // Demo mode only controls the data source (file vs. real Pulumi stack).
        // The real API is always called — DemoApiRepository is never used.
        // Every request body passes this one sanitizer (see ApiRepository). Redirects are not followed, so a header
        // carrying the API key is never replayed to another host.
        services.AddSingleton<IPayloadSanitizer, PayloadSanitizer>();
        services.AddHttpClient<IApiRepository, ApiRepository>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    }
}

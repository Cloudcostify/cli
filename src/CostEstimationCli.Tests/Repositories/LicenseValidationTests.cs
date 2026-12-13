using CostEstimationCli.Configuration;
using CostEstimationCli.Repositories;
using CostEstimationCli.Tests.Support;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace CostEstimationCli.Tests.Repositories;

/// <summary>
/// License validation through the CLI's real service registrations (<see cref="Program.ConfigureServices"/>) and a
/// real socket: the API key must only ever travel in the X-API-Key header. It must never appear in the URL, in any
/// log line at Trace level, or in any exception message, and must never follow a redirect to another host.
/// The key is generated at runtime.
/// </summary>
[NotInParallel]
public class LicenseValidationTests
{
    private static readonly string Key = "k" + Guid.NewGuid().ToString("N") + "Ab9";

    private const string Authorized = "{\"CustomerName\":\"Contoso\",\"IsAuthorized\":true,\"Timestamp\":\"2026-12-12T00:00:00Z\"}";

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _lines = [];

        public string Text
        {
            get { lock (_lines) return string.Join('\n', _lines); }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose() { }

        private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner._lines)
                    owner._lines.Add($"{category} {logLevel} {formatter(state, exception)} {exception}");
            }
        }
    }

    private static (IApiRepository Repository, CapturingLoggerProvider Logs, ServiceProvider Provider) Compose(
        string baseUrl, Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"{CostEstimationSettings.SectionName}:BaseUrl"] = baseUrl,
            ["Logging:LogLevel:Default"] = "Trace",
            [$"{CostEstimationSettings.SectionName}:AllowInsecureLoopbackHttp"] = "true"
        };
        foreach (var (key, value) in extra ?? [])
            settings[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        Program.ConfigureServices(services, configuration, isDemoMode: false);
        services.AddLogging(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IApiRepository>(), logs, provider);
    }

    [Test]
    public async Task TheKeyTravelsOnlyInTheHeader()
    {
        await using var api = new LoopbackHttpServer(_ => LoopbackResponse.Json(Authorized));
        var (repository, logs, provider) = Compose(api.Origin + "/api/cost-estimates");
        await using var _ = provider;

        var result = await repository.ValidateLicenseAsync(Key);

        result.IsAuthorized.Should().BeTrue();
        api.Requests.Should().ContainSingle();
        var request = api.Requests[0];
        request.RequestLine.Should().Be("GET /licensing HTTP/1.1");
        request.Headers.Split("\r\n").Should().Contain($"X-API-Key: {Key}");
        logs.Text.Should().Contain("Validating license", "logging is on at Trace, so a leak would show");
        logs.Text.Should().NotContain(Key);
    }

    [Test]
    [Arguments(401, "Unauthorized")]
    [Arguments(403, "Forbidden")]
    [Arguments(500, "Internal Server Error")]
    public async Task FailedValidationNeverEchoesTheKey(int status, string reason)
    {
        await using var api = new LoopbackHttpServer(_ => new LoopbackResponse(status, reason, $"{{\"error\":\"bad key\"}}"));
        var (repository, logs, provider) = Compose(api.Origin);
        await using var _ = provider;

        var act = async () => await repository.ValidateLicenseAsync(Key);

        var thrown = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        thrown.ToString().Should().NotContain(Key).And.Contain(status.ToString());
        logs.Text.Should().NotContain(Key);
        api.Requests.Should().ContainSingle().Which.RequestLine.Should().NotContain(Key);
    }

    [Test]
    public async Task ARedirectIsNotFollowedSoTheKeyNeverReachesAnotherHost()
    {
        await using var other = new LoopbackHttpServer(_ => LoopbackResponse.Json(Authorized));
        await using var api = new LoopbackHttpServer(_ => new LoopbackResponse(302, "Found", "", $"Location: {other.Origin}/licensing"));
        var (repository, logs, provider) = Compose(api.Origin);
        await using var _ = provider;

        var act = async () => await repository.ValidateLicenseAsync(Key);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.ToString().Should().NotContain(Key);
        api.Requests.Should().ContainSingle();
        other.Requests.Should().BeEmpty("the key must not be replayed to the redirect target");
        logs.Text.Should().NotContain(Key);
    }

    [Test]
    public async Task AnUnreachableApiNeverEchoesTheKey()
    {
        string origin;
        await using (var closed = new LoopbackHttpServer(_ => LoopbackResponse.Json(Authorized)))
            origin = closed.Origin;
        var (repository, logs, provider) = Compose(origin);
        await using var _ = provider;

        var act = async () => await repository.ValidateLicenseAsync(Key);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.ToString().Should().NotContain(Key);
        logs.Text.Should().NotContain(Key);
    }

    [Test]
    [Arguments("\r\nX-Injected: 1")]
    [Arguments("\n")]
    [Arguments(" with space")]
    [Arguments("æøå")]
    public async Task AKeyAHeaderCannotCarryIsRefusedWithoutEchoingIt(string suffix)
    {
        await using var api = new LoopbackHttpServer(_ => LoopbackResponse.Json(Authorized));
        var (repository, logs, provider) = Compose(api.Origin);
        await using var _ = provider;
        var invalid = Key + suffix;

        var act = async () => await repository.ValidateLicenseAsync(invalid);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ToString().Should().NotContain(Key);
        logs.Text.Should().NotContain(Key);
        api.Requests.Should().BeEmpty();
    }

    [Test]
    [Arguments(false, "*must use HTTPS*")]
    [Arguments(true, "*must not contain credentials*")]
    public async Task AnInsecureOrCredentialCarryingBaseUrlIsRefusedBeforeTheKeyIsSent(bool withCredentials, string message)
    {
        await using var api = new LoopbackHttpServer(_ => LoopbackResponse.Json(Authorized));
        var authority = api.Origin["http://".Length..];
        var (repository, logs, provider) = Compose(withCredentials ? $"http://svc:{Key}@{authority}" : api.Origin, new()
        {
            [$"{CostEstimationSettings.SectionName}:AllowInsecureLoopbackHttp"] = withCredentials ? "true" : "false"
        });
        await using var _ = provider;

        var act = async () => await repository.ValidateLicenseAsync(Key);

        (await act.Should().ThrowAsync<ApiEndpoint.InvalidApiUrlException>()).WithMessage(message).Which.ToString().Should().NotContain(Key);
        api.Requests.Should().BeEmpty();
        logs.Text.Should().NotContain(Key);
    }

    [Test]
    public async Task AConfiguredKeyAHeaderCannotCarryIsRefusedWithoutEchoingIt()
    {
        await using var api = new LoopbackHttpServer(_ => LoopbackResponse.Json(Authorized));

        var act = () => Compose(api.Origin, new()
        {
            [$"{CostEstimationSettings.SectionName}:ApiKey"] = Key + "\r\nX-Injected: 1",
            [$"{CostEstimationSettings.SectionName}:Authentication:Enabled"] = "true"
        });

        act.Should().Throw<ArgumentException>().Which.ToString().Should().NotContain(Key);
    }
}

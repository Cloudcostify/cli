using CostEstimationCli.Services.Providers;
using FluentAssertions;
using TUnit.Core;

namespace CostEstimationCli.Tests.Services;

/// <summary>Stack export failures carry a stable code and a fixed message; pulumi's own output is never included.</summary>
public class PulumiStackExporterTests
{
    [Test]
    [Arguments("error: no stack named 'org/proj/dev' found", PulumiExportFailure.StackNotFound)]
    [Arguments("error: stack 'dev' not found", PulumiExportFailure.StackNotFound)]
    [Arguments("error: PULUMI_ACCESS_TOKEN must be set for login during non-interactive mode", PulumiExportFailure.NotLoggedIn)]
    [Arguments("error: [401] Unauthorized: No credentials provided or are invalid.", PulumiExportFailure.NotLoggedIn)]
    [Arguments("error: getting secrets manager: passphrase must be set with PULUMI_CONFIG_PASSPHRASE", PulumiExportFailure.SecretsProviderUnavailable)]
    [Arguments("panic: runtime error", PulumiExportFailure.ExportFailed)]
    [Arguments("", PulumiExportFailure.ExportFailed)]
    public void ErrorOutputIsMappedToAFailureKind(string stderr, PulumiExportFailure expected)
    {
        PulumiCliStackExporter.Classify(stderr).Should().Be(expected);
    }

    [Test]
    public async Task AMissingPulumiCliGivesAnActionableCode()
    {
        var exporter = new PulumiCliStackExporter("pulumi-not-installed-" + Guid.NewGuid().ToString("N"));

        var act = async () => await exporter.ExportAsync("proj", "dev");

        var thrown = (await act.Should().ThrowAsync<PulumiExportException>()).Which;
        thrown.ErrorCode.Should().Be("PULUMI_NOT_INSTALLED");
        thrown.Message.Should().Contain("Install Pulumi");
    }
}

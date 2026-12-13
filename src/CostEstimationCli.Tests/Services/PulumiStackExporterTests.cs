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
    // 401 counts only as an HTTP status: in brackets, after "HTTP"/"status"/"status code", or as "401 Unauthorized".
    [Arguments("error: request failed: HTTP 401", PulumiExportFailure.NotLoggedIn)]
    [Arguments("error: GET https://api.example.invalid/api/user returned status code: 401", PulumiExportFailure.NotLoggedIn)]
    [Arguments("error: login failed (status=401)", PulumiExportFailure.NotLoggedIn)]
    [Arguments("error: 401 Unauthorized", PulumiExportFailure.NotLoggedIn)]
    // A 401 that is part of an ID, address, number or path is not a status code.
    [Arguments("panic: runtime error: invalid memory address\nbackend https://m9c401e7a2b.example.invalid token=m9c401e7a2b", PulumiExportFailure.ExportFailed)]
    [Arguments("error: getting secrets manager: passphrase must be set\npath=/home/a401b/x", PulumiExportFailure.SecretsProviderUnavailable)]
    [Arguments("panic: runtime error at 0x4010ff, line 401", PulumiExportFailure.ExportFailed)]
    [Arguments("error: resource id 74014019 failed", PulumiExportFailure.ExportFailed)]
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

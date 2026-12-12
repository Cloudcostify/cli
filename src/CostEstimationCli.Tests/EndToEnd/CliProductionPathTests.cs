using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using CostEstimationCli.Services.Sanitization;
using CostEstimationCli.Tests.Support;
using FluentAssertions;
using TUnit.Core;

namespace CostEstimationCli.Tests.EndToEnd;

/// <summary>
/// Production-path tests: they run the real <c>cloudcostify</c> binary (its own Program, configuration and DI, no
/// substitutes) against a loopback HTTP listener that stands in for the API, with a test-only fake <c>pulumi</c>
/// first on PATH. They assert what actually arrives at the HTTP boundary and how pulumi was invoked.
/// All secret-looking values are generated at runtime.
/// </summary>
[NotInParallel]
public class CliProductionPathTests
{
    private static readonly string Marker = "m" + Guid.NewGuid().ToString("N");
    private static readonly string CipherMarker = "c" + Guid.NewGuid().ToString("N");

    private static string BinDirectory => AppContext.BaseDirectory;

    private static string FakePulumiDirectory => typeof(CliProductionPathTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "FakePulumiDirectory").Value!;

    private static JsonObject Envelope(bool decrypted) => decrypted
        ? new() { [PayloadSanitizer.SecretSignatureKey] = "1b47061264138c4ac30d75fd1eb44270", ["plaintext"] = $"\"{Marker}\"" }
        : new() { [PayloadSanitizer.SecretSignatureKey] = "1b47061264138c4ac30d75fd1eb44270", ["ciphertext"] = CipherMarker };

    /// <summary>A stack export as `pulumi stack export` prints it: secrets encrypted unless decrypted is true.</summary>
    private static string Export(bool decrypted, string skuName = "Standard_D2s_v5", Func<JsonNode>? vmSize = null) => new JsonObject
    {
        ["version"] = 3,
        ["deployment"] = new JsonObject
        {
            ["manifest"] = new JsonObject { ["time"] = "2026-12-12T00:00:00Z" },
            ["secrets_providers"] = new JsonObject { ["type"] = "service", ["state"] = new JsonObject { ["key"] = Marker } },
            ["resources"] = new JsonArray(
                new JsonObject
                {
                    ["urn"] = "urn:pulumi:dev::proj::pulumi:pulumi:Stack::proj-dev",
                    ["type"] = "pulumi:pulumi:Stack",
                    ["outputs"] = new JsonObject { ["dbPassword"] = Envelope(decrypted) }
                },
                new JsonObject
                {
                    ["urn"] = "urn:pulumi:dev::proj::pulumi:providers:azure-native::explicit",
                    ["type"] = "pulumi:providers:azure-native",
                    ["inputs"] = new JsonObject { ["clientSecret"] = Envelope(decrypted), ["clientId"] = Marker }
                },
                new JsonObject
                {
                    ["urn"] = "urn:pulumi:dev::proj::azure-native:compute:VirtualMachine::vm",
                    ["custom"] = true,
                    ["type"] = "azure-native:compute:VirtualMachine",
                    ["id"] = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm",
                    ["inputs"] = new JsonObject
                    {
                        ["location"] = "West Europe",
                        ["resourceGroupName"] = "rg",
                        ["vmName"] = "vm",
                        ["hardwareProfile"] = new JsonObject { ["vmSize"] = vmSize?.Invoke() ?? skuName },
                        ["osProfile"] = new JsonObject
                        {
                            ["adminPassword"] = Envelope(decrypted),
                            ["customData"] = Marker,
                            ["linuxConfiguration"] = new JsonObject { ["ssh"] = new JsonObject { ["publicKeys"] = new JsonArray(Marker) } }
                        },
                        ["tags"] = new JsonObject { ["owner"] = Marker }
                    },
                    ["outputs"] = new JsonObject { ["privateIp"] = Marker }
                },
                new JsonObject
                {
                    ["urn"] = "urn:pulumi:dev::proj::random:index/randomPassword:RandomPassword::pw",
                    ["custom"] = true,
                    ["type"] = "random:index/randomPassword:RandomPassword",
                    ["id"] = Marker,
                    ["inputs"] = new JsonObject { ["length"] = 24 },
                    ["outputs"] = new JsonObject { ["result"] = Envelope(decrypted) }
                },
                new JsonObject
                {
                    ["urn"] = "urn:pulumi:dev::proj::kubernetes:core/v1:Secret::app",
                    ["custom"] = true,
                    ["type"] = "kubernetes:core/v1:Secret",
                    ["id"] = $"default/{Marker}",
                    ["inputs"] = new JsonObject
                    {
                        ["data"] = new JsonObject { ["token"] = Marker },
                        ["stringData"] = new JsonObject { ["password"] = Marker }
                    }
                }),
            ["metadata"] = new JsonObject()
        }
    }.ToJsonString();

    private sealed record CliRun(int ExitCode, string Output, IReadOnlyList<LoopbackRequest> Requests, string[] PulumiCalls);

    private const string EstimateResponse = "{\"cloudProvider\":\"Azure\",\"currency\":\"USD\",\"aggregateCosts\":{\"PerMonth\":12.5},\"cloudResources\":[]}";

    private static async Task<CliRun> RunCli(string[] args, Dictionary<string, string> environment, string? workingDirectory = null,
        Func<LoopbackRequest, LoopbackResponse>? respond = null)
    {
        var temp = Directory.CreateTempSubdirectory("cloudcostify-e2e-");
        try
        {
            await using var api = new LoopbackHttpServer(respond ?? (_ => LoopbackResponse.Json(EstimateResponse)));
            var callLog = Path.Combine(temp.FullName, "pulumi-calls.log");
            var startInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = workingDirectory ?? temp.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(Path.Combine(BinDirectory, "cloudcostify.dll"));
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);
            foreach (var key in startInfo.Environment.Keys.Where(k => k.StartsWith("CLOUDCOSTIFY_", StringComparison.Ordinal)
                         || k.StartsWith("GITHUB_", StringComparison.Ordinal) || k.StartsWith("Pulumi__", StringComparison.Ordinal)
                         || k is "DOTNET_ENVIRONMENT" or "ASPNETCORE_ENVIRONMENT").ToArray())
                startInfo.Environment.Remove(key);
            startInfo.Environment["PATH"] = FakePulumiDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            startInfo.Environment["CLOUDCOSTIFY_BASE_URL"] = api.Origin + "/api/cost-estimates";
            // The loopback stand-in speaks plain HTTP: the explicit local-test opt-in (HTTPS is required otherwise).
            startInfo.Environment["CostEstimation__AllowInsecureLoopbackHttp"] = "true";
            startInfo.Environment["FAKE_PULUMI_CALL_LOG"] = callLog;
            startInfo.Environment["NO_COLOR"] = "1";
            foreach (var (key, value) in environment)
                startInfo.Environment[key] = value.Replace("{authority}", api.Origin["http://".Length..]);

            using var process = Process.Start(startInfo)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout + await stderr;
            var requests = api.Requests;
            var calls = File.Exists(callLog) ? File.ReadAllLines(callLog) : [];
            return new CliRun(process.ExitCode, output, requests, calls);
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<Dictionary<string, string>> PulumiEnvironment(string directory, string export, string decrypted)
    {
        var encryptedFile = Path.Combine(directory, "export.json");
        var decryptedFile = Path.Combine(directory, "export-decrypted.json");
        await File.WriteAllTextAsync(encryptedFile, export);
        await File.WriteAllTextAsync(decryptedFile, decrypted);
        return new()
        {
            ["CLOUDCOSTIFY_PULUMI_PROJECT_STACK_NAME"] = "dev",
            ["PulumiProjectName"] = "proj",
            ["FAKE_PULUMI_EXPORT"] = encryptedFile,
            ["FAKE_PULUMI_EXPORT_DECRYPTED"] = decryptedFile
        };
    }

    private static void AssertClean(string body)
    {
        body.Should().NotContain(Marker);
        body.Should().NotContain(CipherMarker);
        body.Should().NotContain(PayloadSanitizer.SecretSignatureKey);
        foreach (var forbidden in new[] { "\"outputs\"", "\"secrets_providers\"", "\"manifest\"", "\"metadata\"", "\"tags\"",
                     "\"adminPassword\"", "\"customData\"", "\"ssh\"", "\"data\"", "\"stringData\"", "\"length\"", "pulumi:providers" })
            body.Should().NotContain(forbidden);
    }

    [Test]
    public async Task PulumiStackIsExportedEncryptedAndOnlyAllowlistedFieldsReachTheApi()
    {
        var project = Directory.CreateTempSubdirectory("cloudcostify-e2e-project-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "Pulumi.yaml"), "name: proj\nruntime: dotnet\n");
            var environment = await PulumiEnvironment(project.FullName, Export(decrypted: false), Export(decrypted: true));

            var jsonReport = Path.Combine(project.FullName, "report.json");
            var markdownReport = Path.Combine(project.FullName, "report.md");
            environment["Logging__LogLevel__Default"] = "Trace";
            environment["Logging__LogLevel__CostEstimationCli"] = "Trace";
            environment["Logging__LogLevel__System.Net.Http"] = "Trace";

            var run = await RunCli(["--provider", "pulumi", "--directory", project.FullName,
                "--out-json", jsonReport, "--out-markdown", markdownReport], environment, project.FullName);

            run.ExitCode.Should().Be(0, run.Output);
            foreach (var (name, text) in new[] { ("console and logs", run.Output), ("JSON report", await File.ReadAllTextAsync(jsonReport)),
                         ("Markdown report", await File.ReadAllTextAsync(markdownReport)) })
            {
                text.Should().NotContain(Marker, $"no synthetic secret may reach the {name}");
                text.Should().NotContain(CipherMarker, $"no ciphertext may reach the {name}");
            }
            run.PulumiCalls.Should().ContainSingle();
            var call = run.PulumiCalls[0].Split('\u001e');
            call[0].Split('\u001f').Should().Equal("stack", "export", "--stack", "dev", "--non-interactive");
            call[0].Should().NotContain("--show-secrets", "secrets must never be decrypted on the client");
            call[1].Should().Be("name: proj\\nruntime: dotnet\\n", "the export runs in a minimal workspace that names only the project");

            run.Requests.Should().ContainSingle("a stack export has no steps, so no delta request is made");
            run.Requests[0].RequestLine.Should().StartWith("POST /api/cost-estimates");
            AssertClean(run.Requests[0].Body);
            var sent = JsonNode.Parse(run.Requests[0].Body)!;
            var resources = sent["deployment"]!["resources"]!.AsArray();
            resources.Should().HaveCount(3, "stack and provider resources are dropped; unpriced providers keep urn and type only");
            resources[0]!["inputs"]!["hardwareProfile"]!["vmSize"]!.GetValue<string>().Should().Be("Standard_D2s_v5");
            resources[0]!["inputs"]!["location"]!.GetValue<string>().Should().Be("West Europe");
            resources[1]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(["urn", "type", "custom"]);
            resources[2]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(["urn", "type", "custom"]);
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ASecretShapedValueInAnAllowedFieldRefusesTheRunBeforeAnyRequest()
    {
        var project = Directory.CreateTempSubdirectory("cloudcostify-e2e-project-");
        try
        {
            var token = "ghp_" + Guid.NewGuid().ToString("N");
            var environment = await PulumiEnvironment(project.FullName, Export(false, skuName: token), Export(true, skuName: token));

            var run = await RunCli(["--provider", "pulumi", "--directory", project.FullName], environment, project.FullName);

            run.ExitCode.Should().NotBe(0);
            run.Requests.Should().BeEmpty();
            run.Output.Should().Contain("hardwareProfile.vmSize", "the error names the path");
            run.Output.Should().NotContain(token, "the error never echoes the value");
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments("ciphertext")]
    [Arguments("number")]
    [Arguments("injection")]
    public async Task APriceRelevantValueThatCannotBeSentRefusesTheRunInsteadOfAPartialEstimate(string kind)
    {
        var project = Directory.CreateTempSubdirectory("cloudcostify-e2e-project-");
        try
        {
            Func<JsonNode> vmSize = kind switch
            {
                "ciphertext" => () => Envelope(decrypted: false),
                "number" => () => 42,
                _ => () => "Standard_D2s_v5' or 1 eq 1"
            };
            var environment = await PulumiEnvironment(project.FullName, Export(false, vmSize: vmSize), Export(true, vmSize: vmSize));

            var run = await RunCli(["--provider", "pulumi", "--directory", project.FullName], environment, project.FullName);

            run.ExitCode.Should().NotBe(0);
            run.Requests.Should().BeEmpty("sending the VM without its size would give an incomplete estimate");
            run.Output.Should().Contain("hardwareProfile.vmSize", "the error names the path");
            run.Output.Should().NotContain(CipherMarker);
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [Test]
    public async Task DemoPreviewSendsOnlyAllowlistedFieldsOnTheMainAndTheDeltaRequest()
    {
        var project = Directory.CreateTempSubdirectory("cloudcostify-e2e-project-");
        try
        {
            var preview = new JsonObject
            {
                ["config"] = new JsonObject { ["azure-native:location"] = "swedencentral", ["azure-native:clientSecret"] = Marker },
                ["steps"] = new JsonArray(new JsonObject
                {
                    ["op"] = "create",
                    ["urn"] = "urn:pulumi:dev::proj::azure-native:app:ContainerApp::app",
                    ["newState"] = new JsonObject
                    {
                        ["type"] = "azure-native:app:ContainerApp",
                        ["custom"] = true,
                        ["inputs"] = new JsonObject
                        {
                            ["location"] = "swedencentral",
                            ["resourceGroupName"] = "rg",
                            ["containerAppName"] = "app",
                            ["template"] = new JsonObject
                            {
                                ["containers"] = new JsonArray(new JsonObject
                                {
                                    ["env"] = new JsonArray(new JsonObject { ["name"] = "TOKEN", ["value"] = Marker }),
                                    ["resources"] = new JsonObject { ["cpu"] = 0.5, ["memory"] = "1Gi", ["secretRef"] = Marker }
                                })
                            },
                            ["configuration"] = new JsonObject { ["secrets"] = new JsonArray(new JsonObject { ["value"] = Marker }) }
                        }
                    },
                    ["oldState"] = new JsonObject { ["outputs"] = new JsonObject { ["fqdn"] = Marker } }
                })
            }.ToJsonString();
            var previewFile = Path.Combine(project.FullName, "preview.json");
            await File.WriteAllTextAsync(previewFile, preview);

            var run = await RunCli(["--provider", "pulumi"], new()
            {
                ["Pulumi__DemoMode"] = "true",
                ["Pulumi__DemoDataPath"] = previewFile
            }, project.FullName);

            run.ExitCode.Should().Be(0, run.Output);
            run.Requests.Should().HaveCount(2, "the main estimate and the delta request for the created resource");
            run.Requests.Should().OnlyContain(request => request.RequestLine.StartsWith("POST /api/cost-estimates"),
                "only estimate requests are made; license validation is not part of the CLI flow");
            foreach (var request in run.Requests)
            {
                AssertClean(request.Body);
                request.Body.Should().NotContain("\"env\"").And.NotContain("\"secretRef\"").And.NotContain("\"secrets\"")
                    .And.NotContain("clientSecret");
            }
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(200)]
    [Arguments(401)]
    [Arguments(500)]
    public async Task TheConfiguredApiKeyTravelsOnlyInTheHeaderOfEveryEstimateRequest(int status)
    {
        var project = Directory.CreateTempSubdirectory("cloudcostify-e2e-project-");
        try
        {
            var apiKey = "k" + Guid.NewGuid().ToString("N") + "Ab9";
            var environment = await PulumiEnvironment(project.FullName, Export(decrypted: false), Export(decrypted: true));
            environment["CLOUDCOSTIFY_API_KEY"] = apiKey;
            environment["CostEstimation__Authentication__Enabled"] = "true";
            environment["Logging__LogLevel__Default"] = "Trace";
            environment["Logging__LogLevel__CostEstimationCli"] = "Trace";
            environment["Logging__LogLevel__System.Net.Http"] = "Trace";
            var jsonReport = Path.Combine(project.FullName, "report.json");
            var markdownReport = Path.Combine(project.FullName, "report.md");

            var run = await RunCli(["--provider", "pulumi", "--directory", project.FullName, "--out-json", jsonReport, "--out-markdown", markdownReport],
                environment, project.FullName,
                status == 200 ? null : _ => new LoopbackResponse(status, status == 401 ? "Unauthorized" : "Internal Server Error", "{\"error\":\"x\"}"));

            run.Requests.Should().NotBeEmpty();
            foreach (var request in run.Requests)
            {
                request.RequestLine.Should().NotContain(apiKey, "the key never goes into the URL");
                request.Headers.Split("\r\n").Should().Contain($"X-API-Key: {apiKey}");
                request.Headers.Split("\r\n").Where(line => line.Contains(apiKey)).Should().ContainSingle("the key is only in its own header");
                request.Body.Should().NotContain(apiKey);
            }
            run.Output.Should().NotContain(apiKey, "console and logs at Trace never show the key, also on the error path");
            foreach (var report in new[] { jsonReport, markdownReport }.Where(File.Exists))
                (await File.ReadAllTextAsync(report)).Should().NotContain(apiKey);
            if (status == 200)
                run.ExitCode.Should().Be(0, run.Output);
            else
                run.ExitCode.Should().NotBe(0);
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    public static IEnumerable<(string BaseUrl, string OptIn, string Expected)> RefusedBaseUrls() =>
    [
        ("http://{authority}/api/cost-estimates", "false", "must use HTTPS"),
        ("http://svc:SECRET@{authority}/api/cost-estimates", "true", "must not contain credentials"),
        ("http://api.cloudcostify.invalid/api/cost-estimates", "true", "must use HTTPS"),
        ("not a url", "true", "not a valid")
    ];

    [Test]
    [MethodDataSource(nameof(RefusedBaseUrls))]
    public async Task OnlyHttpsOrAnExplicitLocalLoopbackApiIsEverCalled(string baseUrl, string optIn, string expected)
    {
        var project = Directory.CreateTempSubdirectory("cloudcostify-e2e-project-");
        try
        {
            var environment = await PulumiEnvironment(project.FullName, Export(decrypted: false), Export(decrypted: true));
            environment["CLOUDCOSTIFY_BASE_URL"] = baseUrl.Replace("SECRET", Marker);
            environment["CostEstimation__AllowInsecureLoopbackHttp"] = optIn;

            var run = await RunCli(["--provider", "pulumi", "--directory", project.FullName], environment, project.FullName);

            run.ExitCode.Should().NotBe(0);
            run.Requests.Should().BeEmpty();
            run.PulumiCalls.Should().BeEmpty("the URL is checked before any work starts");
            run.Output.Should().Contain(expected).And.NotContain(Marker);
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    public static IEnumerable<(string Stderr, string ErrorCode)> PulumiFailures() =>
    [
        ("error: no stack named 'dev' found", "PULUMI_STACK_NOT_FOUND"),
        ("error: PULUMI_ACCESS_TOKEN must be set for login during non-interactive mode", "PULUMI_NOT_LOGGED_IN"),
        ("error: constructing secrets manager of type \"passphrase\": passphrase must be set", "PULUMI_SECRETS_PROVIDER_UNAVAILABLE"),
        ("panic: runtime error: invalid memory address", "PULUMI_EXPORT_FAILED")
    ];

    [Test]
    [MethodDataSource(nameof(PulumiFailures))]
    public async Task PulumiErrorOutputNeverReachesTheConsoleOrLogsOnlyAStructuredCode(string stderr, string errorCode)
    {
        var project = Directory.CreateTempSubdirectory("cloudcostify-e2e-project-");
        try
        {
            var environment = await PulumiEnvironment(project.FullName, Export(decrypted: false), Export(decrypted: true));
            // What pulumi prints can carry backend URLs, organisation names, paths or tokens.
            environment["FAKE_PULUMI_STDERR"] = $"{stderr}\nbackend https://{Marker}.example.invalid token={Marker} path=/home/{Marker}";
            environment["FAKE_PULUMI_EXIT"] = "255";
            environment["Logging__LogLevel__Default"] = "Trace";
            environment["Logging__LogLevel__CostEstimationCli"] = "Trace";

            var run = await RunCli(["--provider", "pulumi", "--directory", project.FullName], environment, project.FullName);

            run.ExitCode.Should().NotBe(0);
            run.Requests.Should().BeEmpty();
            run.Output.Should().Contain(errorCode);
            run.Output.Should().NotContain(Marker, "pulumi's own output is never shown or logged");
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [Test]
    public async Task CloudFormationTemplatesAreRefusedBeforeAnyRequest()
    {
        var project = Directory.CreateTempSubdirectory("cloudcostify-e2e-project-");
        try
        {
            Directory.CreateDirectory(Path.Combine(project.FullName, "cdk.out"));
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "cdk.out", "Stack.template.json"),
                $"{{\"AWSTemplateFormatVersion\":\"2010-09-09\",\"Resources\":{{\"Db\":{{\"Type\":\"AWS::RDS::DBInstance\",\"Properties\":{{\"MasterUserPassword\":\"{Marker}\"}}}}}}}}");

            var run = await RunCli(["--provider", "cdk", "--directory", project.FullName], new(), project.FullName);

            run.ExitCode.Should().NotBe(0);
            run.Requests.Should().BeEmpty();
            run.Output.Should().NotContain(Marker);
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }
}

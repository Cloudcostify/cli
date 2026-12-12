using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CostEstimationCli.Configuration;
using CostEstimationCli.Repositories;
using CostEstimationCli.Services;
using CostEstimationCli.Services.Providers;
using CostEstimationCli.Services.Sanitization;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using TUnit.Core;

namespace CostEstimationCli.Tests.Services;

/// <summary>
/// Every request body the CLI sends, on every path (main estimate and the delta request for created resources),
/// contains only allowlisted fields. Secret-looking values are generated at runtime so no literal lives in the repo.
/// </summary>
public class PayloadSanitizerTests
{
    private static readonly string Marker = "m" + Guid.NewGuid().ToString("N");

    private static JsonObject Envelope(string value) => new()
    {
        [PayloadSanitizer.SecretSignatureKey] = "1b47061264138c4ac30d75fd1eb44270",
        ["plaintext"] = $"\"{value}\""
    };

    /// <summary>Inputs with an allowed field next to every dangerous sibling we know of.</summary>
    private static JsonObject ContainerAppInputs() => new()
    {
        ["location"] = "swedencentral",
        ["resourceGroupName"] = "rg-app",
        ["containerAppName"] = "app",
        ["workloadProfileName"] = "Consumption",
        ["template"] = new JsonObject
        {
            ["containers"] = new JsonArray(new JsonObject
            {
                ["image"] = $"registry.example/{Marker}:1",
                ["command"] = new JsonArray($"--token={Marker}"),
                ["env"] = new JsonArray(new JsonObject { ["name"] = "DB", ["value"] = Marker }),
                ["resources"] = new JsonObject { ["cpu"] = 0.5, ["memory"] = "1Gi" }
            }),
            ["scale"] = new JsonObject { ["minReplicas"] = 0, ["maxReplicas"] = 3, ["rules"] = new JsonArray(new JsonObject { ["auth"] = Marker }) }
        },
        ["configuration"] = new JsonObject
        {
            ["secrets"] = new JsonArray(new JsonObject { ["name"] = "s", ["value"] = Marker }),
            ["registries"] = new JsonArray(new JsonObject { ["server"] = "registry.example", ["password"] = Marker }),
            ["ingress"] = new JsonObject { ["customDomains"] = new JsonArray(new JsonObject { ["certificateId"] = Marker }) },
            ["triggerType"] = "Schedule",
            ["scheduleTriggerConfig"] = new JsonObject { ["parallelism"] = 1, ["cronExpression"] = Marker }
        }
    };

    private static JsonObject VirtualMachineInputs() => new()
    {
        ["location"] = "swedencentral",
        ["resourceGroupName"] = "rg-vm",
        ["vmName"] = "vm",
        ["hardwareProfile"] = new JsonObject { ["vmSize"] = "Standard_D2s_v5" },
        ["osProfile"] = new JsonObject
        {
            ["adminUsername"] = Marker,
            ["adminPassword"] = Marker,
            ["customData"] = Marker,
            ["linuxConfiguration"] = new JsonObject
            {
                ["ssh"] = new JsonObject { ["publicKeys"] = new JsonArray(new JsonObject { ["keyData"] = Marker }) }
            }
        },
        ["sku"] = new JsonObject { ["name"] = "Standard", ["tier"] = "Standard", ["note"] = Envelope(Marker), ["owner"] = "[secret]" }
    };

    private static JsonObject KeyVaultInputs() => new()
    {
        ["location"] = "swedencentral",
        ["resourceGroupName"] = "rg-kv",
        ["vaultName"] = "kv",
        ["properties"] = new JsonObject
        {
            ["sku"] = new JsonObject { ["name"] = "standard", ["family"] = Marker },
            ["tenantId"] = Marker,
            ["accessPolicies"] = new JsonArray(new JsonObject { ["objectId"] = Marker })
        }
    };

    private static JsonObject LoadBalancerInputs() => new()
    {
        ["location"] = "swedencentral",
        ["resourceGroupName"] = "rg-lb",
        ["loadBalancerName"] = "lb",
        ["sku"] = new JsonObject { ["name"] = "Standard" },
        ["loadBalancingRules"] = new JsonArray(new JsonObject { ["name"] = Marker }, new JsonObject { ["name"] = Marker }),
        ["outboundRules"] = new JsonArray(new JsonObject { ["name"] = Marker })
    };

    private static JsonObject Resource(string type, string name, JsonObject inputs) => new()
    {
        ["urn"] = $"urn:pulumi:dev::proj::azure-native:{type}::{name}",
        ["custom"] = true,
        ["type"] = $"azure-native:{type}",
        ["id"] = $"/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/x/{name}",
        ["inputs"] = inputs,
        ["outputs"] = new JsonObject { ["connectionString"] = Marker, ["key"] = Envelope(Marker) },
        ["additionalSecretOutputs"] = new JsonArray("key"),
        ["parent"] = "urn:pulumi:dev::proj::pulumi:pulumi:Stack::proj-dev",
        ["provider"] = $"urn:pulumi:dev::proj::pulumi:providers:azure-native::default::{Marker}"
    };

    private static JsonObject[] Resources() =>
    [
        Resource("app:ContainerApp", "app", ContainerAppInputs()),
        Resource("compute:VirtualMachine", "vm", VirtualMachineInputs()),
        Resource("keyvault:Vault", "kv", KeyVaultInputs()),
        Resource("network:LoadBalancer", "lb", LoadBalancerInputs())
    ];

    private static JsonObject ProviderResource() => new()
    {
        ["urn"] = "urn:pulumi:dev::proj::pulumi:providers:azure-native::default",
        ["custom"] = true,
        ["type"] = "pulumi:providers:azure-native",
        ["inputs"] = new JsonObject { ["clientSecret"] = Marker, ["clientId"] = Marker, ["subscriptionId"] = Envelope(Marker) }
    };

    /// <summary>A stack export with decrypted secret values, the worst case the allowlist must handle.</summary>
    private static string StackExport()
    {
        var resources = new JsonArray(
            new JsonObject
            {
                ["urn"] = "urn:pulumi:dev::proj::pulumi:pulumi:Stack::proj-dev",
                ["type"] = "pulumi:pulumi:Stack",
                ["outputs"] = new JsonObject { ["password"] = Envelope(Marker) }
            },
            ProviderResource());
        foreach (var resource in Resources())
            resources.Add(resource);
        return new JsonObject
        {
            ["version"] = 3,
            ["deployment"] = new JsonObject
            {
                ["manifest"] = new JsonObject { ["time"] = "2026-12-11T00:00:00Z", ["magic"] = Marker },
                ["secrets_providers"] = new JsonObject { ["type"] = "passphrase", ["state"] = new JsonObject { ["salt"] = Marker } },
                ["resources"] = resources,
                ["metadata"] = new JsonObject { ["note"] = Marker }
            }
        }.ToJsonString();
    }

    /// <summary>The shape `pulumi preview --json` produces, with creates so the delta request is exercised.</summary>
    private static string Preview()
    {
        var steps = new JsonArray(new JsonObject
        {
            ["op"] = "create",
            ["urn"] = "urn:pulumi:dev::proj::pulumi:providers:azure-native::default",
            ["newState"] = ProviderResource()
        });
        foreach (var resource in Resources())
            steps.Add(new JsonObject
            {
                ["op"] = "create",
                ["urn"] = resource["urn"]!.GetValue<string>(),
                ["newState"] = resource,
                ["oldState"] = new JsonObject { ["inputs"] = new JsonObject { ["password"] = Marker } },
                ["detailedDiff"] = new JsonObject { [Marker] = new JsonObject { ["kind"] = "add" } }
            });
        return new JsonObject
        {
            ["config"] = new JsonObject
            {
                ["azure-native:location"] = "swedencentral",
                ["azure-native:clientSecret"] = Marker,
                ["proj:dbPassword"] = "[secret]"
            },
            ["steps"] = steps,
            ["duration"] = 1,
            ["changeSummary"] = new JsonObject { ["create"] = 5 }
        }.ToJsonString();
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"cloudProvider\":\"Azure\",\"currency\":\"USD\",\"aggregateCosts\":{\"PerMonth\":1},\"cloudResources\":[]}",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private static (CostEstimationService Service, CapturingHandler Handler) Pipeline(string providerJson)
    {
        var handler = new CapturingHandler();
        var settings = Substitute.For<IOptions<CostEstimationSettings>>();
        settings.Value.Returns(new CostEstimationSettings { BaseUrl = "http://localhost/api/cost-estimates", AllowInsecureLoopbackHttp = true });
        var repository = new ApiRepository(new HttpClient(handler), settings, Substitute.For<ILogger<ApiRepository>>(), new PayloadSanitizer());
        var provider = Substitute.For<IInfrastructureProvider>();
        provider.Name.Returns("pulumi");
        provider.DisplayName.Returns("Pulumi");
        provider.ExtractResourceJsonAsync(Arg.Any<CancellationToken>()).Returns(providerJson);
        var delta = new DeltaCalculationService(repository, Substitute.For<ILogger<DeltaCalculationService>>());
        return (new CostEstimationService(provider, repository, Substitute.For<ILogger<CostEstimationService>>(), delta), handler);
    }

    private static void AssertClean(IEnumerable<string> bodies)
    {
        foreach (var body in bodies)
        {
            body.Should().NotContain(Marker, "no secret, output, provider credential or unlisted input may leave the CLI");
            body.Should().NotContain(PayloadSanitizer.SecretSignatureKey);
            body.Should().NotContain("[secret]");
            foreach (var forbidden in new[] { "\"outputs\"", "\"secrets_providers\"", "\"manifest\"", "\"metadata\"", "\"oldState\"",
                         "\"detailedDiff\"", "\"env\"", "\"image\"", "\"command\"", "\"secrets\"", "\"registries\"", "\"ingress\"",
                         "\"adminPassword\"", "\"accessPolicies\"", "\"pulumi:providers", "\"parent\"", "\"provider\"" })
                body.Should().NotContain(forbidden);
        }
    }

    [Test]
    public async Task StackExportWithDecryptedSecretsSendsOnlyAllowlistedFields()
    {
        var (service, handler) = Pipeline(StackExport());

        await service.EstimateCostAsync();

        handler.Bodies.Should().HaveCount(1, "a stack export has no steps, so no delta request is made");
        AssertClean(handler.Bodies);
        var sent = JsonNode.Parse(handler.Bodies[0])!;
        sent["deployment"]!["resources"]!.AsArray().Should().HaveCount(4, "stack and provider resources are dropped");
    }

    [Test]
    public async Task PreviewSendsOnlyAllowlistedFieldsOnTheMainAndTheDeltaRequest()
    {
        var (service, handler) = Pipeline(Preview());

        await service.EstimateCostAsync();

        handler.Bodies.Should().HaveCount(2, "the main estimate and the delta request for created resources");
        AssertClean(handler.Bodies);
    }

    [Test]
    public void ProjectionKeepsExactlyTheAllowedPricingFields()
    {
        var sent = JsonNode.Parse(new PayloadSanitizer().Sanitize(Preview()))!;

        sent["config"]!.ToJsonString().Should().Be("{\"azure-native:location\":\"swedencentral\"}");
        var steps = sent["steps"]!.AsArray();
        steps.Should().HaveCount(4);
        var app = steps[0]!["newState"]!;
        app.ToJsonString().Should().Be(
            "{\"urn\":\"urn:pulumi:dev::proj::azure-native:app:ContainerApp::app\",\"type\":\"azure-native:app:ContainerApp\","
            + "\"custom\":true,\"id\":\"/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/x/app\","
            + "\"inputs\":{\"location\":\"swedencentral\",\"resourceGroupName\":\"rg-app\",\"containerAppName\":\"app\","
            + "\"workloadProfileName\":\"Consumption\",\"template\":{\"containers\":[{\"resources\":{\"cpu\":0.5,\"memory\":\"1Gi\"}}],"
            + "\"scale\":{\"minReplicas\":0,\"maxReplicas\":3}},\"configuration\":{\"triggerType\":\"Schedule\","
            + "\"scheduleTriggerConfig\":{\"parallelism\":1}}}}");
        steps[1]!["newState"]!["inputs"]!.ToJsonString().Should().Be(
            "{\"location\":\"swedencentral\",\"resourceGroupName\":\"rg-vm\",\"vmName\":\"vm\",\"sku\":{\"name\":\"Standard\",\"tier\":\"Standard\"},"
            + "\"hardwareProfile\":{\"vmSize\":\"Standard_D2s_v5\"},\"osProfile\":{\"linuxConfiguration\":{}}}",
            "secrets off the allowlist are dropped, and OS configuration is presence-only");
        steps[2]!["newState"]!["inputs"]!["properties"]!.ToJsonString().Should().Be("{\"sku\":{\"name\":\"standard\"}}");
        var lb = steps[3]!["newState"]!["inputs"]!;
        lb["loadBalancingRules"]!.ToJsonString().Should().Be("[{},{}]", "rules are count-only");
        lb["outboundRules"]!.ToJsonString().Should().Be("[{}]");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ASecretOnAPriceRelevantPathRefusesThePayloadInsteadOfDroppingIt(bool envelope)
    {
        var preview = JsonNode.Parse(Preview())!;
        var steps = preview["steps"]!.AsArray();
        var vm = steps.Select((step, index) => (step, index))
            .Single(s => s.step!["newState"]?["type"]?.GetValue<string>() == "azure-native:compute:VirtualMachine");
        vm.step!["newState"]!["inputs"]!["hardwareProfile"]!["vmSize"] = envelope ? Envelope(Marker) : "[secret]";
        var (service, handler) = Pipeline(preview.ToJsonString());

        var act = async () => await service.EstimateCostAsync();

        (await act.Should().ThrowAsync<PayloadSanitizer.RefusedPricingInputException>())
            .Which.Path.Should().Be($"$.steps[{vm.index}].newState.inputs.hardwareProfile.vmSize");
        handler.Bodies.Should().BeEmpty("a missing VM size would price the VM incompletely");
    }

    [Test]
    [Arguments("{\"$schema\":\"https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#\",\"resources\":[]}")]
    [Arguments("{\"AWSTemplateFormatVersion\":\"2010-09-09\",\"Resources\":{}}")]
    [Arguments("{}")]
    [Arguments("[]")]
    [Arguments("not json")]
    public async Task UnknownShapesAreRefusedBeforeAnyRequest(string payload)
    {
        var (service, handler) = Pipeline(payload);

        var act = async () => await service.EstimateCostAsync();

        await act.Should().ThrowAsync<PayloadSanitizer.UnsupportedPayloadException>();
        handler.Bodies.Should().BeEmpty();
    }
}

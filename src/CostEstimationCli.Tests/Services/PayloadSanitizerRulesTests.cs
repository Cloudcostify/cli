using System.Text.Json.Nodes;
using CostEstimationCli.Services.Providers;
using CostEstimationCli.Services.Sanitization;
using FluentAssertions;
using TUnit.Core;

namespace CostEstimationCli.Tests.Services;

/// <summary>Value-level rules of the outbound allowlist: what must pass, what is dropped, what refuses the payload.</summary>
public class PayloadSanitizerRulesTests
{
    private const string Urn = "urn:pulumi:dev::proj::azure-native:compute:VirtualMachine::vm";

    private static string Export(JsonObject inputs, string type = "azure-native:compute:VirtualMachine", string? id = null,
        string urn = Urn) => new JsonObject
    {
        ["deployment"] = new JsonObject
        {
            ["resources"] = new JsonArray(new JsonObject
            {
                ["urn"] = urn,
                ["type"] = type,
                ["custom"] = true,
                ["id"] = id,
                ["inputs"] = inputs
            })
        }
    }.ToJsonString();

    private static JsonObject Sent(string payload) =>
        JsonNode.Parse(new PayloadSanitizer().Sanitize(payload))!["deployment"]!["resources"]![0]!.AsObject();

    private static JsonNode Inputs(string json) => JsonNode.Parse(json)!;

    public static IEnumerable<(string Inputs, string Expected)> RealisticValues() =>
    [
        ("{\"location\":\"West Europe\"}", "{\"location\":\"West Europe\"}"),
        ("{\"privateZoneName\":\"privatelink.blob.core.windows.net\"}", "{\"privateZoneName\":\"privatelink.blob.core.windows.net\"}"),
        ("{\"template\":{\"containers\":[{\"resources\":{\"cpu\":0.25,\"memory\":\"0.5Gi\"}}]}}",
            "{\"template\":{\"containers\":[{\"resources\":{\"cpu\":0.25,\"memory\":\"0.5Gi\"}}]}}"),
        ("{\"spec\":{\"suspendTimeoutDuration\":\"300s\",\"autoscalingLimitMinCu\":0.5}}",
            "{\"spec\":{\"autoscalingLimitMinCu\":0.5,\"suspendTimeoutDuration\":\"300s\"}}"),
        ("{\"storageProfile\":{\"imageReference\":{\"offer\":\"0001-com-ubuntu-server-jammy\"}}}",
            "{\"storageProfile\":{\"imageReference\":{\"offer\":\"0001-com-ubuntu-server-jammy\"}}}"),
        ("{\"billingProfile\":{\"maxPrice\":-1}}", "{\"billingProfile\":{\"maxPrice\":-1}}"),
        ("{\"vnetConfiguration\":{\"infrastructureSubnetId\":\"/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/My-RG/providers/Microsoft.Network/virtualNetworks/VNet01/subnets/Infra\"}}",
            "{\"vnetConfiguration\":{\"infrastructureSubnetId\":\"/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/My-RG/providers/Microsoft.Network/virtualNetworks/VNet01/subnets/Infra\"}}"),
        ("{\"parent\":\"projects/p1/branches/production\"}", "{\"parent\":\"projects/p1/branches/production\"}"),
        ("{\"privateLinkServiceConnections\":[{\"groupIds\":[\"blob\",\"queue\"],\"privateLinkServiceId\":\"/x\"}]}",
            "{\"privateLinkServiceConnections\":[{\"groupIds\":[\"blob\",\"queue\"]}]}"),
        ("{\"sku\":{\"name\":\"Standard_D2s_v5\",\"capacity\":2}}", "{\"sku\":{\"name\":\"Standard_D2s_v5\",\"capacity\":2}}"),
        ("{\"zoneRedundant\":true,\"isGeneralPurposeV2\":false}", "{\"zoneRedundant\":true,\"isGeneralPurposeV2\":false}")
    ];

    [Test]
    public void FreeTextTheApiDoesNotReadIsNotSent()
    {
        var inputs = Sent(Export(Inputs(
            "{\"kubernetesVersion\":\"1.29.2\",\"storageProfile\":{\"imageReference\":{\"offer\":\"WindowsServer\","
            + "\"publisher\":\"MicrosoftWindowsServer\",\"sku\":\"2022-datacenter\",\"version\":\"latest\"}},"
            + "\"virtualMachineProfile\":{\"storageProfile\":{\"imageReference\":{\"publisher\":\"Canonical\",\"version\":\"latest\"}}}}").AsObject()))["inputs"]!;

        inputs["storageProfile"]!["imageReference"]!.AsObject().Select(p => p.Key).Should().Equal("offer");
        inputs["virtualMachineProfile"]!["storageProfile"]!["imageReference"]!.AsObject().Should().BeEmpty();
        inputs.AsObject().ContainsKey("kubernetesVersion").Should().BeFalse();
    }

    [Test]
    public void AValueWithATrailingLineBreakIsNotATokenAndIsDropped()
    {
        Sent(Export(Inputs("{\"hardwareProfile\":{\"vmSize\":\"Standard_D2s_v5\\n\"},\"location\":\"westeurope\\n\"}").AsObject()))["inputs"]!
            .ToJsonString().Should().Be("{\"hardwareProfile\":{}}");
    }

    [Test]
    [MethodDataSource(nameof(RealisticValues))]
    public void RealWorldValuesOnAllowedPathsAreKeptUnchanged(string inputs, string expected)
    {
        Sent(Export(Inputs(inputs).AsObject()))["inputs"]!.ToJsonString().Should().Be(expected);
    }

    [Test]
    [Arguments("/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/RG/providers/Microsoft.Compute/virtualMachines/VM1")]
    [Arguments("projects/p1/branches/b1")]
    [Arguments("/applications/11111111-2222-3333-4444-555555555555")]
    public void ResourceIdsTheApiParsesAreKept(string id)
    {
        Sent(Export(new JsonObject(), id: id))["id"]!.GetValue<string>().Should().Be(id);
    }

    [Test]
    [Arguments("vm-generated-0a1b2c")]
    [Arguments("default/app-secret")]
    public void OtherResourceIdsAreDropped(string id)
    {
        Sent(Export(new JsonObject(), id: id)).ContainsKey("id").Should().BeFalse();
    }

    public static IEnumerable<string> SecretShapes() =>
    [
        "ghp_" + new string('a', 36),
        "github_pat_" + new string('b', 30),
        "AKIA" + "ABCDEFGHIJKLMNOP",
        "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl",
        "DefaultEndpointsProtocol=https;AccountName=a;AccountKey=" + new string('k', 20),
        "Server=db;User Id=u;Password=" + new string('p', 12),
        "-----BEGIN PRIVATE KEY-----",
        "Qm9yZGVyIn5vdGhlcjQ3Wk1xUjJ4VGg3YkZjNnBMOHdZ"
    ];

    [Test]
    [MethodDataSource(nameof(SecretShapes))]
    public void ASecretShapedValueInAnAllowedFieldRefusesThePayloadAndNamesOnlyThePath(string secret)
    {
        var act = () => new PayloadSanitizer().Sanitize(Export(new JsonObject
        {
            ["hardwareProfile"] = new JsonObject { ["vmSize"] = secret }
        }));

        act.Should().Throw<PayloadSanitizer.SecretValueException>()
            .Where(ex => ex.Path == "$.deployment.resources[0].inputs.hardwareProfile.vmSize" && !ex.Message.Contains(secret));
    }

    [Test]
    public void SecretShapesAreAlsoRefusedInUrnsIdsAndConfig()
    {
        var token = "ghp_" + new string('z', 36);
        ((Action)(() => new PayloadSanitizer().Sanitize(Export(new JsonObject(), urn: $"urn:pulumi:dev::proj::azure-native:compute:VirtualMachine::{token}"))))
            .Should().Throw<PayloadSanitizer.SecretValueException>();
        ((Action)(() => new PayloadSanitizer().Sanitize(Export(new JsonObject(), id: token))))
            .Should().Throw<PayloadSanitizer.SecretValueException>();
        ((Action)(() => new PayloadSanitizer().Sanitize($"{{\"config\":{{\"azure-native:location\":\"{token}\"}},\"steps\":[]}}")))
            .Should().Throw<PayloadSanitizer.SecretValueException>();
    }

    [Test]
    public void ValuesOfTheWrongTypeAreDropped()
    {
        var inputs = Sent(Export(new JsonObject
        {
            ["vCores"] = "two",
            ["zoneRedundant"] = "yes",
            ["location"] = 12,
            ["sku"] = new JsonObject { ["name"] = new JsonObject { ["nested"] = "x" }, ["capacity"] = "3" },
            ["hardwareProfile"] = new JsonObject { ["vmSize"] = "Standard D2 v5; drop" }
        }))["inputs"]!;

        inputs.ToJsonString().Should().Be("{\"sku\":{},\"hardwareProfile\":{}}");
    }

    [Test]
    public void NestedAndUnknownFieldsUnderAnAllowedSubtreeAreDropped()
    {
        var inputs = Sent(Export(new JsonObject
        {
            ["template"] = new JsonObject
            {
                ["containers"] = new JsonArray(new JsonObject
                {
                    ["resources"] = new JsonObject { ["cpu"] = 0.5, ["secretRef"] = "db-password", ["extra"] = new JsonObject { ["k"] = "v" } },
                    ["probes"] = new JsonArray(new JsonObject { ["httpGet"] = new JsonObject { ["httpHeaders"] = new JsonArray("Authorization") } })
                }),
                ["volumes"] = new JsonArray(new JsonObject { ["secrets"] = new JsonArray("s") })
            },
            ["configuration"] = new JsonObject
            {
                ["scheduleTriggerConfig"] = new JsonObject { ["parallelism"] = 2, ["cronExpression"] = "0 0 * * *" }
            },
            ["unknownTopLevel"] = "value",
            ["properties"] = new JsonObject { ["sku"] = new JsonObject { ["name"] = "standard" }, ["tenantId"] = "t" }
        }, type: "azure-native:app:Job"))["inputs"]!;

        inputs.ToJsonString().Should().Be(
            "{\"properties\":{\"sku\":{\"name\":\"standard\"}},\"template\":{\"containers\":[{\"resources\":{\"cpu\":0.5}}]},"
            + "\"configuration\":{\"scheduleTriggerConfig\":{\"parallelism\":2}}}");
    }

    [Test]
    [Arguments("random:index/randomPassword:RandomPassword", "urn:pulumi:dev::proj::random:index/randomPassword:RandomPassword::pw")]
    [Arguments("kubernetes:core/v1:Secret", "urn:pulumi:dev::proj::kubernetes:core/v1:Secret::app")]
    public void ResourcesOfProvidersTheApiDoesNotPriceKeepOnlyUrnTypeAndCustom(string type, string urn)
    {
        var sent = Sent(Export(new JsonObject
        {
            ["length"] = 24,
            ["data"] = new JsonObject { ["token"] = "value" },
            ["stringData"] = new JsonObject { ["password"] = "value" }
        }, type: type, id: "generated-value", urn: urn));

        sent.Select(property => property.Key).Should().BeEquivalentTo(["urn", "type", "custom"]);
    }

    [Test]
    public void TheStackExportCommandNeverDecryptsSecrets()
    {
        PulumiCliStackExporter.Arguments("dev").Should().Equal("stack", "export", "--stack", "dev", "--non-interactive");
        PulumiCliStackExporter.Arguments("org/proj/dev").Should().NotContain("--show-secrets");
    }
}

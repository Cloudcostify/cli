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
        string? urn = null) => new JsonObject
    {
        ["deployment"] = new JsonObject
        {
            ["resources"] = new JsonArray(new JsonObject
            {
                ["urn"] = urn ?? $"urn:pulumi:dev::proj::{type}::r",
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
    public void AValueWithATrailingLineBreakIsNotATokenAndRefusesThePayload()
    {
        var act = () => Sent(Export(Inputs("{\"hardwareProfile\":{\"vmSize\":\"Standard_D2s_v5\\n\"}}").AsObject()));

        act.Should().Throw<PayloadSanitizer.RefusedPricingInputException>()
            .Which.Path.Should().Be("$.deployment.resources[0].inputs.hardwareProfile.vmSize");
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
    [Arguments("vm-generated-0a1b2c", true)]
    [Arguments("default/app-db", true)]
    [Arguments("0123-456789-abcde", true)]
    [Arguments("has space", false)]
    [Arguments("a//b", false)]
    [Arguments("x?filter=1", false)]
    public void OpaqueIdsOfPricedResourcesAreKeptAndMalformedOnesRefuseThePayload(string id, bool kept)
    {
        var act = () => Sent(Export(new JsonObject(), id: id));

        if (kept)
            act().Should().ContainKey("id").WhoseValue!.GetValue<string>().Should().Be(id);
        else
            act.Should().Throw<PayloadSanitizer.RefusedPricingInputException>().Which.Path.Should().Be("$.deployment.resources[0].id");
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

    public static IEnumerable<(string Inputs, string Path)> WrongTypes() =>
    [
        ("{\"vCores\":\"two\"}", "vCores"),
        ("{\"zoneRedundant\":\"yes\"}", "zoneRedundant"),
        ("{\"location\":12}", "location"),
        ("{\"sku\":{\"name\":{\"nested\":\"x\"}}}", "sku.name"),
        ("{\"sku\":{\"capacity\":\"3\"}}", "sku.capacity"),
        ("{\"sku\":{\"capacity\":1e13}}", "sku.capacity"),
        ("{\"sku\":\"Standard\"}", "sku"),
        ("{\"hardwareProfile\":{\"vmSize\":\"Standard D2 v5; drop\"}}", "hardwareProfile.vmSize"),
        ("{\"agentPoolProfiles\":{\"count\":3}}", "agentPoolProfiles"),
        ("{\"agentPoolProfiles\":[null]}", "agentPoolProfiles[0]"),
        ("{\"loadBalancingRules\":{}}", "loadBalancingRules"),
        ("{\"osProfile\":{\"linuxConfiguration\":true}}", "osProfile.linuxConfiguration"),
        ("{\"privateLinkServiceConnections\":[{\"groupIds\":[\"blob\",7]}]}", "privateLinkServiceConnections[0].groupIds[1]")
    ];

    [Test]
    [MethodDataSource(nameof(WrongTypes))]
    public void EveryPriceRelevantValueOfTheWrongTypeRefusesThePayload(string inputs, string path)
    {
        var act = () => Sent(Export(Inputs(inputs).AsObject()));

        act.Should().Throw<PayloadSanitizer.RefusedPricingInputException>()
            .Which.Path.Should().Be($"$.deployment.resources[0].inputs.{path}");
    }

    private static string Step(string urn, string op = "create", string type = "azure-native:compute:VirtualMachine", string inputs = "{}") =>
        $"{{\"steps\":[{{\"op\":\"{op}\",\"urn\":\"{urn}\",\"newState\":{{\"type\":\"{type}\",\"custom\":true,\"inputs\":{inputs}}}}}]}}";

    public static IEnumerable<(string Payload, string Path)> InvalidStructures() =>
    [
        (Step("not-a-urn"), "$.steps[0].urn"),
        (Step("urn:pulumi:dev::proj::azure-native:compute:VirtualMachine::vm one"), "$.steps[0].urn"),
        ("{\"steps\":[{\"op\":\"create\",\"newState\":{\"type\":\"azure-native:compute:VirtualMachine\"}}]}", "$.steps[0].urn"),
        ("{\"steps\":[\"vm\"]}", "$.steps[0]"),
        ("{\"steps\":{}}", "$.steps"),
        (Step(Urn, op: "explode"), "$.steps[0].op"),
        (Step(Urn, type: "azure native"), "$.steps[0].newState.type"),
        ("{\"steps\":[{\"op\":\"create\",\"urn\":\"" + Urn + "\",\"newState\":\"x\"}]}", "$.steps[0].newState"),
        (Step(Urn, inputs: "[]"), "$.steps[0].newState.inputs"),
        ("{\"deployment\":{\"resources\":[{\"type\":\"azure-native:compute:VirtualMachine\",\"inputs\":{}}]}}", "$.deployment.resources[0].urn"),
        ("{\"deployment\":{\"resources\":[{\"urn\":\"" + Urn + "\",\"inputs\":{}}]}}", "$.deployment.resources[0].type"),
        ("{\"deployment\":{\"resources\":{}}}", "$.deployment.resources"),
        ("{\"config\":{\"azure-native:location\":\"west europe!\"},\"steps\":[]}", "$.config['azure-native:location']"),
        ("{\"config\":{\"azure-native:subscriptionId\":\"sub-1\"},\"steps\":[]}", "$.config['azure-native:subscriptionId']")
    ];

    [Test]
    [MethodDataSource(nameof(InvalidStructures))]
    public void APotentiallyBillableResourceWithAnInvalidIdentityOrStructureRefusesThePayload(string payload, string path)
    {
        var act = () => new PayloadSanitizer().Sanitize(payload);

        act.Should().Throw<PayloadSanitizer.RefusedPricingInputException>().Which.Path.Should().Be(path);
    }

    private const string ProviderUrn = "urn:pulumi:dev::proj::pulumi:providers:azure-native::default";
    private const string StackUrn = "urn:pulumi:dev::proj::pulumi:pulumi:Stack::proj-dev";

    private static string StepWithState(string urn, string stateUrn, string type, string op = "create") =>
        $"{{\"steps\":[{{\"op\":\"{op}\",\"urn\":\"{urn}\",\"newState\":{{\"urn\":\"{stateUrn}\",\"type\":\"{type}\",\"custom\":true,\"inputs\":{{\"location\":\"westeurope\"}}}}}}]}}";

    private static string ExportResource(string urn, string type) =>
        $"{{\"deployment\":{{\"resources\":[{{\"urn\":\"{urn}\",\"type\":\"{type}\",\"inputs\":{{}}}}]}}}}";

    public static IEnumerable<(string Payload, string Path)> InconsistentIdentities() =>
    [
        (StepWithState(Urn, "urn:pulumi:dev::proj::azure-native:compute:VirtualMachine::other", "azure-native:compute:VirtualMachine"), "$.steps[0].newState.urn"),
        (StepWithState(Urn, Urn, "azure-native:compute:VirtualMachineScaleSet"), "$.steps[0].newState.type"),
        // A billable resource must not pass as an internal Pulumi resource, in either direction.
        (StepWithState(Urn, Urn, "pulumi:providers:azure-native"), "$.steps[0].newState.type"),
        (StepWithState(ProviderUrn, ProviderUrn, "azure-native:compute:VirtualMachine"), "$.steps[0].newState.type"),
        (StepWithState(StackUrn, Urn, "azure-native:compute:VirtualMachine"), "$.steps[0].newState.urn"),
        (ExportResource(Urn, "azure-native:compute:VirtualMachineScaleSet"), "$.deployment.resources[0].type"),
        (ExportResource(StackUrn, "azure-native:compute:VirtualMachine"), "$.deployment.resources[0].type"),
        (ExportResource(Urn, "pulumi:pulumi:Stack"), "$.deployment.resources[0].type")
    ];

    [Test]
    [MethodDataSource(nameof(InconsistentIdentities))]
    public void AnInconsistentUrnOrTypeRefusesThePayloadBeforeTheResourceIsClassified(string payload, string path)
    {
        var act = () => new PayloadSanitizer().Sanitize(payload);

        act.Should().Throw<PayloadSanitizer.RefusedPricingInputException>().Which.Path.Should().Be(path);
    }

    [Test]
    public void ConsistentInternalResourcesAreStillLeftOut()
    {
        var sent = JsonNode.Parse(new PayloadSanitizer().Sanitize(
            "{\"steps\":[" + StepWithState(ProviderUrn, ProviderUrn, "pulumi:providers:azure-native")[10..^2] + ","
            + "{\"op\":\"create\",\"urn\":\"" + StackUrn + "\"},"
            + StepWithState(Urn, Urn, "azure-native:compute:VirtualMachine")[10..^2] + "]}"))!;

        sent["steps"]!.AsArray().Select(step => step!["urn"]!.GetValue<string>()).Should().Equal(Urn);
    }

    [Test]
    [Arguments("create")]
    [Arguments("update")]
    [Arguments("same")]
    [Arguments("replace")]
    [Arguments("create-replacement")]
    [Arguments("import")]
    [Arguments("read")]
    [Arguments("refresh")]
    public void AStepPricedFromItsNewStateMustCarryOne(string op)
    {
        foreach (var payload in new[]
                 {
                     $"{{\"steps\":[{{\"op\":\"{op}\",\"urn\":\"{Urn}\"}}]}}",
                     $"{{\"steps\":[{{\"op\":\"{op}\",\"urn\":\"{Urn}\",\"newState\":null}}]}}"
                 })
        {
            var act = () => new PayloadSanitizer().Sanitize(payload);

            act.Should().Throw<PayloadSanitizer.RefusedPricingInputException>().Which.Path.Should().Be("$.steps[0].newState");
        }
    }

    [Test]
    [Arguments("delete")]
    [Arguments("delete-replaced")]
    [Arguments("discard")]
    [Arguments("discard-replaced")]
    [Arguments("remove-pending-replace")]
    public void DeleteOperationsWithoutANewStateAreKept(string op)
    {
        var sent = JsonNode.Parse(new PayloadSanitizer().Sanitize($"{{\"steps\":[{{\"op\":\"{op}\",\"urn\":\"{Urn}\",\"oldState\":{{\"x\":1}}}}]}}"))!;

        sent["steps"]!.ToJsonString().Should().Be($"[{{\"op\":\"{op}\",\"urn\":\"{Urn}\"}}]");
    }

    [Test]
    public void AnExplicitNullInConfigIsPassedOnUnchanged()
    {
        var sent = JsonNode.Parse(new PayloadSanitizer().Sanitize("{\"config\":{\"azure-native:location\":null},\"steps\":[]}"))!;

        sent["config"]!.ToJsonString().Should().Be("{\"azure-native:location\":null}");
    }

    [Test]
    public void PulumiUnknownValuesAndExplicitNullsAreNotTreatedAsInvalid()
    {
        var inputs = Sent(Export(Inputs(
            "{\"location\":\"swedencentral\",\"vnetConfiguration\":{\"infrastructureSubnetId\":\"" + PayloadSanitizer.UnknownValue + "\"},"
            + "\"sku\":{\"capacity\":\"" + PayloadSanitizer.UnknownValue + "\",\"tier\":null}}").AsObject()))["inputs"]!;

        inputs.ToJsonString().Should().Be(
            "{\"location\":\"swedencentral\",\"sku\":{\"tier\":null,\"capacity\":\"" + PayloadSanitizer.UnknownValue + "\"},"
            + "\"vnetConfiguration\":{\"infrastructureSubnetId\":\"" + PayloadSanitizer.UnknownValue + "\"}}",
            "an unknown and an explicit null are passed on unchanged, exactly as the raw payload carried them");
    }

    [Test]
    public void StackAndProviderResourcesAreNotBillableAndAreLeftOut()
    {
        var sent = JsonNode.Parse(new PayloadSanitizer().Sanitize(
            "{\"deployment\":{\"resources\":[{\"urn\":\"urn:pulumi:dev::proj::pulumi:pulumi:Stack::proj-dev\",\"type\":\"pulumi:pulumi:Stack\"},"
            + "{\"urn\":\"urn:pulumi:dev::proj::pulumi:providers:azure-native::default\",\"type\":\"pulumi:providers:azure-native\",\"inputs\":{\"x\":1}},"
            + "{\"urn\":\"" + Urn + "\",\"type\":\"azure-native:compute:VirtualMachine\",\"inputs\":{}}]}}"))!;

        sent["deployment"]!["resources"]!.AsArray().Select(r => r!["type"]!.GetValue<string>())
            .Should().Equal("azure-native:compute:VirtualMachine");
    }

    [Test]
    public void UnpricedProvidersKeepTheirIdentitySoTheApiReportsThemAsUnsupported()
    {
        var sent = Sent(Export(Inputs("{\"anything\":{\"nested\":[1,\"x\"]},\"length\":\"not-a-number\"}").AsObject(),
            type: "random:index/randomPassword:RandomPassword", urn: "urn:pulumi:dev::proj::random:index/randomPassword:RandomPassword::pw"));

        sent.Select(p => p.Key).Should().BeEquivalentTo(["urn", "type", "custom"], "other providers are sent by identity only");
    }

    /// <summary>Every allowlisted path, with a valid value of its kind.</summary>
    private static JsonObject FullInputs()
    {
        var root = new JsonObject();
        foreach (var path in PayloadSanitizer.AllowlistedInputPaths)
        {
            JsonNode node = root;
            var parts = path.Split('.');
            for (var i = 0; i < parts.Length; i++)
            {
                var isArray = parts[i].EndsWith("[]", StringComparison.Ordinal);
                var key = isArray ? parts[i][..^2] : parts[i];
                var last = i == parts.Length - 1;
                var obj = node as JsonObject ?? node.AsArray()[0]!.AsObject();
                if (last)
                {
                    JsonNode leaf = key switch
                    {
                        "location" => "swedencentral",
                        "loadBalancingRules" or "outboundRules" or "privateEndpointConnections" => new JsonArray(new JsonObject(), new JsonObject()),
                        "linuxConfiguration" or "windowsConfiguration" => new JsonObject(),
                        "infrastructureSubnetId" or "parent" or "workspaceId" => "projects/p1/branches/b1",
                        _ when path.Contains("Redundant") || path.Contains("disabled") || path.Contains("internal")
                               || path.Contains("Enabled") || path.Contains("V2") || path.Contains("noSuspension") || path.Contains("createBeforeDelete") => true,
                        _ when key is "groupIds" => new JsonArray("blob", "queue"),
                        _ => key.Any(char.IsUpper) && (key.EndsWith("Cu") || key.EndsWith("GB") || key.EndsWith("IOps") || key.EndsWith("Price")
                                || key.EndsWith("Replicas") || key.EndsWith("Limit") || key.EndsWith("Timeout") || key.EndsWith("Minutes"))
                             || key is "count" or "capacity" or "cpu" or "vCores" or "parallelism" or "min" or "max"
                            ? 2 : "tok-" + key
                    };
                    obj[key] = isArray ? new JsonArray(leaf) : leaf;
                }
                else
                {
                    if (obj[key] is null)
                        obj[key] = isArray ? new JsonArray(new JsonObject()) : new JsonObject();
                    node = obj[key]!;
                }
            }
        }
        return root;
    }

    [Test]
    public void NoPresentPriceRelevantValueIsEverDropped()
    {
        var inputs = FullInputs();
        var sent = Sent(Export(inputs.DeepClone().AsObject()))["inputs"]!;

        foreach (var path in PayloadSanitizer.AllowlistedInputPaths)
        {
            JsonNode? source = inputs, projected = sent;
            foreach (var raw in path.Split('.'))
            {
                var key = raw.TrimEnd('[', ']');
                source = source is JsonArray a ? a[0]![key] : source![key];
                projected = projected is JsonArray b ? b[0]![key] : projected?[key];
            }
            projected.Should().NotBeNull($"'{path}' was present in the input");
            if (source is JsonValue)
                projected!.ToJsonString().Should().Be(source.ToJsonString(), $"'{path}' is sent unchanged");
        }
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

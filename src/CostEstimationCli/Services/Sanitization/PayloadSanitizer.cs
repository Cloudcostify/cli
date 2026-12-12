using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CostEstimationCli.Services.Sanitization;

/// <summary>
/// The CLI's single sanitization mechanism and the only way a payload leaves it. Builds a NEW document that contains
/// nothing but explicitly allowlisted, type-checked paths of a Pulumi preview (<c>steps</c>) or stack export
/// (<c>deployment.resources</c>). Everything else is dropped: outputs, old state, diffs, providers, the stack manifest,
/// secrets-provider configuration, metadata and any input that is not on the list.
/// </summary>
/// <remarks>
/// The structural allowlist is the control. Rules, applied in this order:
/// <list type="number">
/// <item>Only listed paths are copied, and each kept value must match the type of its path (token, location, resource
/// path, bounded number, bool). A mismatch drops that value; the API then treats the field as missing, which fails
/// closed. Pulumi secret envelopes and masked <c>"[secret]"</c> values are dropped, also on an allowed path.</item>
/// <item>Inputs and IDs are only sent for providers the API prices (azure-native, azuread, databricks). Resources of
/// other providers keep only urn, type and op, so the API can report them as unsupported.</item>
/// <item>Payloads of any other shape are refused before a request is made.</item>
/// <item>Defense in depth only: every string that survives the allowlist is also checked against known secret shapes
/// (token prefixes, JWTs, connection-string keys, PEM headers, long high-entropy strings). A hit refuses the whole
/// payload; the error names the JSON path, never the value. This heuristic is not what keeps secrets out; the
/// allowlist is.</item>
/// </list>
/// The list is data, not pricing logic: it names only the input paths the estimation API reads (verified against the
/// API's code and its response parity), so free-text fields the API ignores, such as image publisher, image version
/// or Kubernetes version, are not sent. Paths are exact, so a dangerous sibling such as
/// <c>template.containers[].env</c> next to <c>template.containers[].resources.cpu</c> is never copied.
/// </remarks>
public sealed class PayloadSanitizer : IPayloadSanitizer
{
    /// <summary>Pulumi's secret signature key; any object carrying it is a secret value (plaintext or ciphertext).</summary>
    public const string SecretSignatureKey = "4dabf18193072939515e22adb298388d";

    private const string MaskedSecret = "[secret]";

    private enum Kind { Token, Location, ResourcePath, Number, Bool, PresenceOnly, CountOnly }

    private static readonly string[] PricedProviderPrefixes = ["azure-native:", "azuread:", "databricks:"];

    private static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    {
        "same", "create", "update", "delete", "replace", "create-replacement", "delete-replaced", "read",
        "read-replacement", "refresh", "discard", "discard-replaced", "remove-pending-replace", "import",
        "import-replacement"
    };

    // Exact input paths relative to inputs, with the type every value must have. "[]" marks an array of elements.
    private static readonly (string Path, Kind Kind)[] InputPaths =
    [
        // Placement and identity.
        ("location", Kind.Location), ("resourceGroupName", Kind.Token), ("__createBeforeDelete", Kind.Bool),
        ("vmName", Kind.Token), ("vmScaleSetName", Kind.Token), ("containerAppName", Kind.Token),
        ("publicIpAddressName", Kind.Token), ("loadBalancerName", Kind.Token), ("environmentName", Kind.Token),
        ("privateZoneName", Kind.Token), ("privateEndpointName", Kind.Token), ("virtualNetworkName", Kind.Token),
        ("networkSecurityGroupName", Kind.Token), ("resourceName", Kind.Token), ("vaultName", Kind.Token),
        ("registryName", Kind.Token), ("replicationName", Kind.Token), ("jobName", Kind.Token),
        ("accountName", Kind.Token), ("subnetName", Kind.Token), ("containerName", Kind.Token),
        ("queueName", Kind.Token), ("serverName", Kind.Token), ("databaseName", Kind.Token),
        ("managedInstanceName", Kind.Token),

        // SKU and sizing.
        ("sku.name", Kind.Token), ("sku.tier", Kind.Token), ("sku.capacity", Kind.Number),
        ("sku.family", Kind.Token), ("sku.size", Kind.Token), ("properties.sku.name", Kind.Token),
        ("hardwareProfile.vmSize", Kind.Token), ("priority", Kind.Token), ("billingProfile.maxPrice", Kind.Number),
        ("storageProfile.imageReference.offer", Kind.Token),
        ("osProfile.linuxConfiguration", Kind.PresenceOnly), ("osProfile.windowsConfiguration", Kind.PresenceOnly),
        ("virtualMachineProfile.priority", Kind.Token), ("virtualMachineProfile.billingProfile.maxPrice", Kind.Number),
        ("virtualMachineProfile.storageProfile.imageReference.offer", Kind.Token),
        ("virtualMachineProfile.osProfile.linuxConfiguration", Kind.PresenceOnly),
        ("virtualMachineProfile.osProfile.windowsConfiguration", Kind.PresenceOnly),
        ("agentPoolProfiles[].count", Kind.Number), ("agentPoolProfiles[].name", Kind.Token),
        ("agentPoolProfiles[].osType", Kind.Token), ("agentPoolProfiles[].vmSize", Kind.Token),
        ("licenseType", Kind.Token), ("vCores", Kind.Number),
        ("storageSizeInGB", Kind.Number), ("storageIOps", Kind.Number), ("memorySizeInGB", Kind.Number),
        ("zoneRedundant", Kind.Bool), ("requestedBackupStorageRedundancy", Kind.Token),
        ("isGeneralPurposeV2", Kind.Bool), ("estimatedBillablePitrBackupStorageInGB", Kind.Number),
        ("estimatedLtrBackupStorageInGB", Kind.Number),

        // Networking.
        ("publicIPAllocationMethod", Kind.Token), ("publicIPAddressVersion", Kind.Token),
        ("loadBalancingRules", Kind.CountOnly), ("outboundRules", Kind.CountOnly),
        ("serviceEndpoints[].service", Kind.Token), ("privateLinkServiceConnections[].groupIds", Kind.Token),

        // Container Apps.
        ("vnetConfiguration.infrastructureSubnetId", Kind.ResourcePath), ("vnetConfiguration.internal", Kind.Bool),
        ("plannedMaintenanceEnabled", Kind.Bool), ("workloadProfiles[].workloadProfileType", Kind.Token),
        ("privateEndpointConnections", Kind.CountOnly), ("workloadProfileName", Kind.Token),
        ("template.containers[].resources.cpu", Kind.Number), ("template.containers[].resources.memory", Kind.Token),
        ("template.scale.minReplicas", Kind.Number), ("template.scale.maxReplicas", Kind.Number),
        ("configuration.triggerType", Kind.Token), ("configuration.replicaTimeout", Kind.Number),
        ("configuration.replicaRetryLimit", Kind.Number),
        ("configuration.manualTriggerConfig.parallelism", Kind.Number),
        ("configuration.scheduleTriggerConfig.parallelism", Kind.Number),
        ("configuration.eventTriggerConfig.parallelism", Kind.Number),

        // Storage.
        ("accessTier", Kind.Token), ("kind", Kind.Token),

        // Databricks Lakebase.
        ("projectId", Kind.Token), ("name", Kind.Token), ("parent", Kind.ResourcePath), ("branchId", Kind.Token),
        ("endpointId", Kind.Token), ("databaseId", Kind.Token), ("providerConfig.workspaceId", Kind.ResourcePath),
        ("autoscaling.minCu", Kind.Number), ("autoscaling.maxCu", Kind.Number),
        ("autoscaling.suspendAfterMinutes", Kind.Number),
        ("spec.disabled", Kind.Bool), ("spec.group.min", Kind.Number), ("spec.group.max", Kind.Number),
        .. LakebaseEndpointSettings("spec"), .. LakebaseEndpointSettings("spec.defaultEndpointSettings"),
        .. LakebaseEndpointSettings("initialEndpointSpec"),
        ("initialEndpointSpec.group.min", Kind.Number), ("initialEndpointSpec.group.max", Kind.Number)
    ];

    private static IEnumerable<(string, Kind)> LakebaseEndpointSettings(string prefix) =>
    [
        ($"{prefix}.autoscalingLimitMinCu", Kind.Number), ($"{prefix}.autoscalingLimitMaxCu", Kind.Number),
        ($"{prefix}.noSuspension", Kind.Bool), ($"{prefix}.suspendTimeoutDuration", Kind.Token)
    ];

    private static readonly PathNode InputTree = PathNode.Build(InputPaths);

    private static readonly Regex TokenShape = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex LocationShape = new("^[A-Za-z][A-Za-z0-9 ]{0,63}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex PathShape = new("^/?[A-Za-z0-9._()-]+(/[A-Za-z0-9._()-]+){0,40}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex TypeShape = new("^[A-Za-z0-9][A-Za-z0-9:/._-]{0,199}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex GuidShape = new("^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArmIdShape = new("^/subscriptions/[^/]+(/[^/]+)*\\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex LakebaseIdShape = new("^projects/[^/]+(/[^/]+)*\\z", RegexOptions.CultureInvariant);
    private static readonly Regex EntraIdShape = new("^(/?[A-Za-z]+/)?[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\\z", RegexOptions.CultureInvariant);

    private static readonly Regex SecretShape = new(
        "^(gh[pousr]_|github_pat_|glpat-|xox[abprs]-|AKIA|ASIA|sk-|sk_live_|rk_live_|AIza|cc_live_|cc_test_)"
        + "|^eyJ[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+\\."
        + "|(AccountKey|SharedAccessKey|SharedAccessSignature|Password|Pwd|ClientSecret)\\s*="
        + "|-----BEGIN",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex KeyAlphabet = new("^[A-Za-z0-9+/=_-]+\\z", RegexOptions.CultureInvariant);

    /// <summary>Thrown when a payload is not a Pulumi preview or stack export. Nothing is sent.</summary>
    public class UnsupportedPayloadException(string message) : InvalidOperationException(message);

    /// <summary>Thrown when an otherwise allowed value looks like a secret. The message names the path only.</summary>
    public sealed class SecretValueException(string path)
        : UnsupportedPayloadException($"A value at '{path}' looks like a secret; nothing was sent.")
    {
        public string Path { get; } = path;
    }

    public string Sanitize(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 128 });
        }
        catch (JsonException)
        {
            throw new UnsupportedPayloadException("The infrastructure payload is not valid JSON; nothing was sent.");
        }

        if (root is not JsonObject source)
            throw new UnsupportedPayloadException("The infrastructure payload is not a Pulumi preview or stack export; nothing was sent.");

        var result = new JsonObject();
        if (source["config"] is JsonObject config)
        {
            var projectedConfig = new JsonObject();
            if (Checked(config["azure-native:location"], Kind.Location, "$.config['azure-native:location']") is { } location)
                projectedConfig["azure-native:location"] = location;
            if (Text(config["azure-native:subscriptionId"], "$.config['azure-native:subscriptionId']") is { } subscription
                && GuidShape.IsMatch(subscription))
                projectedConfig["azure-native:subscriptionId"] = subscription;
            if (projectedConfig.Count > 0)
                result["config"] = projectedConfig;
        }

        var shapeRecognized = false;
        if (source["steps"] is JsonArray steps)
        {
            shapeRecognized = true;
            var projectedSteps = new JsonArray();
            var index = 0;
            foreach (var step in steps.OfType<JsonObject>())
            {
                var at = $"$.steps[{index++}]";
                var urn = Urn(step["urn"], $"{at}.urn");
                if (urn is null || IsPulumiInternalUrn(urn))
                    continue;
                var projected = new JsonObject();
                if (Text(step["op"], $"{at}.op") is { } op && Operations.Contains(op))
                    projected["op"] = op;
                projected["urn"] = urn;
                if (ProjectResource(step["newState"] as JsonObject, $"{at}.newState") is { } state && !IsPulumiInternal(state))
                    projected["newState"] = state;
                projectedSteps.Add(projected);
            }
            result["steps"] = projectedSteps;
        }

        if (source["deployment"] is JsonObject deployment && deployment["resources"] is JsonArray resources)
        {
            shapeRecognized = true;
            var projectedResources = new JsonArray();
            var index = 0;
            foreach (var resource in resources.OfType<JsonObject>())
                if (ProjectResource(resource, $"$.deployment.resources[{index++}]") is { } projected
                    && projected["urn"] is not null && !IsPulumiInternal(projected))
                    projectedResources.Add(projected);
            result["deployment"] = new JsonObject { ["resources"] = projectedResources };
        }

        if (!shapeRecognized)
            throw new UnsupportedPayloadException(
                "Only Pulumi previews and stack exports can be estimated; nothing was sent for this provider.");

        return result.ToJsonString();
    }

    private static JsonObject? ProjectResource(JsonObject? resource, string at)
    {
        if (resource is null || IsSecret(resource))
            return null;
        var projected = new JsonObject();
        var urn = Urn(resource["urn"], $"{at}.urn");
        if (urn is not null)
            projected["urn"] = urn;
        var type = Text(resource["type"], $"{at}.type");
        if (type is not null && TypeShape.IsMatch(type))
            projected["type"] = type;
        if (resource["custom"] is JsonValue custom && custom.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            projected["custom"] = custom.GetValueKind() == JsonValueKind.True;

        // Inputs and IDs only for providers the API prices; anything else is reported as unsupported by the API.
        if (type is null || !PricedProviderPrefixes.Any(prefix => type.StartsWith(prefix, StringComparison.Ordinal)))
            return projected;

        if (Text(resource["id"], $"{at}.id") is { } id && id.Length <= 1024
            && (ArmIdShape.IsMatch(id) || LakebaseIdShape.IsMatch(id) || EntraIdShape.IsMatch(id)) && PathShape.IsMatch(id))
            projected["id"] = id;
        if (resource["inputs"] is JsonObject inputs && !IsSecret(inputs))
            projected["inputs"] = ProjectObject(inputs, InputTree, $"{at}.inputs");
        return projected;
    }

    private static JsonObject ProjectObject(JsonObject source, PathNode node, string at)
    {
        var result = new JsonObject();
        foreach (var (key, child) in node.Children)
        {
            var value = source[key];
            if (value is null || IsSecret(value))
                continue;

            var path = $"{at}.{key}";
            var projected = child.IsArray ? ProjectArray(value, child, path) : ProjectValue(value, child, path);
            if (projected is not null)
                result[key] = projected;
        }
        return result;
    }

    private static JsonNode? ProjectArray(JsonNode value, PathNode node, string at)
    {
        if (value is not JsonArray array)
            return null;
        var result = new JsonArray();
        var index = 0;
        foreach (var element in array)
        {
            var path = $"{at}[{index++}]";
            if (element is null || IsSecret(element))
                continue;
            if (ProjectValue(element, node, path) is { } projected)
                result.Add(projected);
        }
        return result;
    }

    private static JsonNode? ProjectValue(JsonNode value, PathNode node, string at)
    {
        if (node.Kind is { } kind)
            return kind switch
            {
                Kind.PresenceOnly => value is JsonObject ? new JsonObject() : null,
                Kind.CountOnly => value is JsonArray list ? new JsonArray(list.Select(_ => (JsonNode?)new JsonObject()).ToArray()) : null,
                _ when value is JsonArray list => CheckedList(list, kind, at),
                _ => Checked(value, kind, at)
            };
        return value is JsonObject obj ? ProjectObject(obj, node, at) : null;
    }

    private static JsonArray? CheckedList(JsonArray list, Kind kind, string at)
    {
        var values = list.Select((item, index) => Checked(item, kind, $"{at}[{index}]")).ToArray();
        return values.All(value => value is not null) ? new JsonArray(values) : null;
    }

    /// <summary>A value of the expected type, or null (dropped). Secret-shaped strings refuse the payload.</summary>
    private static JsonValue? Checked(JsonNode? node, Kind kind, string at)
    {
        if (node is not JsonValue value)
            return null;
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                var text = Text(value, at);
                return text is not null && kind switch
                {
                    Kind.Token => TokenShape.IsMatch(text),
                    Kind.Location => LocationShape.IsMatch(text),
                    Kind.ResourcePath => text.Length <= 1024 && PathShape.IsMatch(text),
                    _ => false
                } ? JsonValue.Create(text) : null;
            case JsonValueKind.Number when kind == Kind.Number:
                return value.TryGetValue<decimal>(out var number) && number is >= -1_000_000_000_000m and <= 1_000_000_000_000m
                    ? JsonValue.Create(number) : null;
            case JsonValueKind.True or JsonValueKind.False when kind == Kind.Bool:
                return JsonValue.Create(value.GetValueKind() == JsonValueKind.True);
            default:
                return null;
        }
    }

    /// <summary>The string value, checked for secret shapes; null for a non-string or the masked "[secret]".</summary>
    private static string? Text(JsonNode? node, string at)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            return null;
        var text = value.GetValue<string>();
        if (text == MaskedSecret)
            return null;
        if (LooksLikeSecret(text))
            throw new SecretValueException(at);
        return text;
    }

    internal static bool LooksLikeSecret(string text)
    {
        if (SecretShape.IsMatch(text) || HighEntropy(text))
            return true;
        // URNs and resource paths: every segment on its own (a secret can hide in a name segment).
        return (text.Contains('/') || text.Contains(':'))
            && text.Split(['/', ':'], StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment != text && (SecretShape.IsMatch(segment) || HighEntropy(segment)));
    }

    private static bool HighEntropy(string text)
    {
        // Long strings in a key alphabet that mix upper case, lower case and digits and carry high entropy. Resource
        // paths are exempt as a whole: they are long and mixed-case by nature; their segments are checked one by one.
        if (text.Length < 32 || ArmIdShape.IsMatch(text) || LakebaseIdShape.IsMatch(text) || !KeyAlphabet.IsMatch(text))
            return false;
        if (!text.Any(char.IsAsciiLetterUpper) || !text.Any(char.IsAsciiLetterLower) || !text.Any(char.IsAsciiDigit))
            return false;
        var entropy = text.GroupBy(c => c).Sum(group =>
        {
            var p = (double)group.Count() / text.Length;
            return -p * Math.Log2(p);
        });
        return entropy >= 4.0;
    }

    private static string? Urn(JsonNode? node, string at)
    {
        var urn = Text(node, at);
        if (urn is null || urn.Length > 1024)
            return null;
        var parts = urn.Split("::");
        return parts.Length == 4 && parts[0].StartsWith("urn:pulumi:", StringComparison.Ordinal)
            && TokenShape.IsMatch(parts[0][11..]) && TokenShape.IsMatch(parts[1])
            && parts[2].Split('$').All(TypeShape.IsMatch) && TokenShape.IsMatch(parts[3])
            ? urn : null;
    }

    private static bool IsSecret(JsonNode node) => node is JsonObject obj && obj.ContainsKey(SecretSignatureKey);

    private static bool IsPulumiInternal(JsonObject state) =>
        state["type"] is JsonValue type && type.GetValue<string>().StartsWith("pulumi:", StringComparison.Ordinal);

    private static bool IsPulumiInternalUrn(string urn) =>
        urn.Split("::") is { Length: 4 } parts && parts[2].Split('$')[^1].StartsWith("pulumi:", StringComparison.Ordinal);

    private sealed class PathNode
    {
        public Dictionary<string, PathNode> Children { get; } = new(StringComparer.Ordinal);
        public Kind? Kind { get; private set; }
        public bool IsArray { get; private set; }

        public static PathNode Build(IEnumerable<(string Path, Kind Kind)> paths)
        {
            var root = new PathNode();
            foreach (var (path, kind) in paths)
            {
                var node = root;
                foreach (var raw in path.Split('.'))
                {
                    var isArray = raw.EndsWith("[]", StringComparison.Ordinal);
                    var key = isArray ? raw[..^2] : raw;
                    if (!node.Children.TryGetValue(key, out var child))
                        node.Children[key] = child = new PathNode();
                    child.IsArray |= isArray;
                    node = child;
                }
                node.Kind = kind;
            }
            return root;
        }
    }
}

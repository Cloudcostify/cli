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
/// <item>Only listed input paths are copied. Everything off the list is dropped; the API does not read it, so
/// dropping it cannot change an estimate (verified by response parity over the API's regression cases).</item>
/// <item>Nothing the API needs is ever dropped silently. A potentially billable resource with an invalid identity
/// (URN, type, ID) or structure, and any value on a listed path that is a Pulumi secret or does not match its type
/// (token, region, resource path, bounded number, bool, list), refuses the whole payload with
/// <see cref="RefusedPricingInputException"/>: no partial estimate is shown. A resource's identity must be consistent:
/// a step's <c>newState.urn</c> (when present) must equal the step URN, and the resource type must equal the type the
/// URN names, before the resource is classified. A step whose operation is priced from its new state (anything but the
/// delete family) must carry one. On an allowlisted path, an explicit JSON <c>null</c> and Pulumi's unknown
/// placeholder are both passed on unchanged, exactly as the raw payload carried them; an absent field stays absent.
/// (A null element inside a list, and a null <c>id</c>, <c>custom</c> or <c>inputs</c>, are not values on an allowlisted
/// path: the first refuses, the others count as absent.)</item>
/// <item>Resources of providers the API does not price keep only urn, type and custom, so the API reports them as
/// unsupported. The stack and provider resources (type <c>pulumi:*</c>) are never billable and are left out.</item>
/// <item>Payloads of any other shape are refused before a request is made.</item>
/// <item>Defense in depth only: every string that is sent is also checked against known secret shapes (token prefixes,
/// JWTs, connection-string keys, PEM headers, long high-entropy strings). A hit refuses the payload; the error names
/// the JSON path, never the value. The allowlist, not this heuristic, is what keeps secrets out.</item>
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

    /// <summary>
    /// Operations whose new state is what gets priced. Only the delete family (delete, delete-replaced, discard,
    /// discard-replaced, remove-pending-replace) legitimately has no new state.
    /// </summary>
    private static readonly HashSet<string> OperationsWithNewState = new(StringComparer.Ordinal)
    {
        "same", "create", "update", "replace", "create-replacement", "read", "read-replacement", "refresh", "import",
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

    private static readonly Regex SecretShape = new(
        "^(gh[pousr]_|github_pat_|glpat-|xox[abprs]-|AKIA|ASIA|sk-|sk_live_|rk_live_|AIza|cc_live_|cc_test_)"
        + "|^eyJ[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+\\."
        + "|(AccountKey|SharedAccessKey|SharedAccessSignature|Password|Pwd|ClientSecret)\\s*="
        + "|-----BEGIN",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex KeyAlphabet = new("^[A-Za-z0-9+/=_-]+\\z", RegexOptions.CultureInvariant);

    /// <summary>Pulumi's placeholder for a value that is not known until deployment. It is public and carries no data.</summary>
    public const string UnknownValue = "04da6b54-80e4-46f7-96ec-b56ff0331ba9";

    /// <summary>Thrown when a payload cannot be sent safely or completely. Nothing is sent.</summary>
    public class UnsupportedPayloadException(string message) : InvalidOperationException(message);

    /// <summary>
    /// Thrown when a value the API needs for pricing, or the identity or structure of a resource, is invalid, so
    /// sending the rest would risk an incomplete estimate. The message names the JSON path, never the value.
    /// </summary>
    public class RefusedPricingInputException(string path, string reason)
        : UnsupportedPayloadException($"The value at '{path}' {reason}. Nothing was sent, so no partial estimate is shown.")
    {
        public string Path { get; } = path;
    }

    /// <summary>Thrown when a value looks like a secret. The message names the path only.</summary>
    public sealed class SecretValueException(string path)
        : RefusedPricingInputException(path, "looks like a secret")
    {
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
        if (source["config"] is { } configNode)
        {
            if (configNode is not JsonObject config)
                throw new RefusedPricingInputException("$.config", "is not an object");
            var projectedConfig = new JsonObject();
            if (Present(config["azure-native:location"], "$.config['azure-native:location']") is { } locationNode)
                projectedConfig["azure-native:location"] = Checked(locationNode, Kind.Location, "$.config['azure-native:location']");
            else if (config.ContainsKey("azure-native:location"))
                projectedConfig["azure-native:location"] = null;
            if (Present(config["azure-native:subscriptionId"], "$.config['azure-native:subscriptionId']") is { } subscriptionNode)
            {
                const string at = "$.config['azure-native:subscriptionId']";
                var subscription = Text(subscriptionNode, at);
                if (subscription is null || !(GuidShape.IsMatch(subscription) || subscription == UnknownValue))
                    throw new RefusedPricingInputException(at, "is not a subscription GUID");
                projectedConfig["azure-native:subscriptionId"] = subscription;
            }
            else if (config.ContainsKey("azure-native:subscriptionId"))
                projectedConfig["azure-native:subscriptionId"] = null;
            if (projectedConfig.Count > 0)
                result["config"] = projectedConfig;
        }

        var shapeRecognized = false;
        if (source["steps"] is { } stepsNode)
        {
            if (stepsNode is not JsonArray steps)
                throw new RefusedPricingInputException("$.steps", "is not an array");
            shapeRecognized = true;
            var projectedSteps = new JsonArray();
            for (var index = 0; index < steps.Count; index++)
            {
                var at = $"$.steps[{index}]";
                if (steps[index] is not JsonObject step)
                    throw new RefusedPricingInputException(at, "is not a resource step");
                var urn = Urn(step["urn"], $"{at}.urn");
                var op = Text(step["op"], $"{at}.op");
                if (op is null || !Operations.Contains(op))
                    throw new RefusedPricingInputException($"{at}.op", "is not a known Pulumi operation");
                var projected = new JsonObject { ["op"] = op, ["urn"] = urn };
                if (Present(step["newState"], $"{at}.newState") is { } newState)
                {
                    // Identity is checked (newState urn and type against the step URN) before the resource is
                    // classified, so a resource cannot pass as an internal Pulumi resource, or as another type.
                    var state = ProjectResource(newState, $"{at}.newState", urn);
                    if (IsPulumiInternalType(state["type"]!.GetValue<string>()))
                        continue;
                    projected["newState"] = state;
                }
                else if (IsPulumiInternalType(UrnType(urn)))
                    continue;
                else if (OperationsWithNewState.Contains(op))
                    throw new RefusedPricingInputException($"{at}.newState", $"is required for a '{op}' step");
                projectedSteps.Add(projected);
            }
            result["steps"] = projectedSteps;
        }

        if (source["deployment"] is JsonObject deployment && deployment["resources"] is { } resourcesNode)
        {
            if (resourcesNode is not JsonArray resources)
                throw new RefusedPricingInputException("$.deployment.resources", "is not an array");
            shapeRecognized = true;
            var projectedResources = new JsonArray();
            for (var index = 0; index < resources.Count; index++)
            {
                var at = $"$.deployment.resources[{index}]";
                var urn = Urn((resources[index] as JsonObject)?["urn"], $"{at}.urn");
                var resource = ProjectResource(resources[index]!, at, urn);
                if (!IsPulumiInternalType(resource["type"]!.GetValue<string>()))
                    projectedResources.Add(resource);
            }
            result["deployment"] = new JsonObject { ["resources"] = projectedResources };
        }

        if (!shapeRecognized)
            throw new UnsupportedPayloadException(
                "Only Pulumi previews and stack exports can be estimated; nothing was sent for this provider.");

        return result.ToJsonString();
    }

    /// <summary>
    /// A resource of a step's new state or a stack export. Its identity (urn, type) must be valid, and for priced
    /// providers every allowlisted value that is present must be valid; otherwise the payload is refused.
    /// </summary>
    private static JsonObject ProjectResource(JsonNode node, string at, string urn)
    {
        if (node is not JsonObject resource)
            throw new RefusedPricingInputException(at, "is not a resource object");
        if (IsSecret(resource))
            throw new RefusedPricingInputException(at, "is a Pulumi secret and cannot be priced");

        if (Present(resource["urn"], $"{at}.urn") is { } ownUrn && Text(ownUrn, $"{at}.urn") != urn)
            throw new RefusedPricingInputException($"{at}.urn", "does not match the step's URN");
        var type = Text(resource["type"], $"{at}.type");
        if (type is null || !TypeShape.IsMatch(type))
            throw new RefusedPricingInputException($"{at}.type", "is not a valid resource type");
        if (type != UrnType(urn))
            throw new RefusedPricingInputException($"{at}.type", "does not match the resource type in the URN");
        var projected = new JsonObject { ["urn"] = urn, ["type"] = type };
        if (Present(resource["custom"], $"{at}.custom") is { } custom)
            projected["custom"] = custom is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                ? value.GetValueKind() == JsonValueKind.True
                : throw new RefusedPricingInputException($"{at}.custom", "is not a boolean");

        // Providers the API does not price keep only their identity; the API reports them as unsupported (visible,
        // never silently priced at zero). Their inputs are not read by the API, so nothing of them is sent.
        if (!PricedProviderPrefixes.Any(prefix => type.StartsWith(prefix, StringComparison.Ordinal)))
            return projected;

        if (Present(resource["id"], $"{at}.id") is { } idNode)
        {
            var id = Text(idNode, $"{at}.id");
            if (id is null || id.Length > 1024 || !(id.Length == 0 || id == UnknownValue || PathShape.IsMatch(id)))
                throw new RefusedPricingInputException($"{at}.id", "is not a valid resource ID");
            if (id.Length > 0)
                projected["id"] = id;
        }
        if (Present(resource["inputs"], $"{at}.inputs") is { } inputs)
            projected["inputs"] = inputs is JsonObject inputObject
                ? ProjectObject(inputObject, InputTree, $"{at}.inputs")
                : throw new RefusedPricingInputException($"{at}.inputs", "is not an object");
        return projected;
    }

    private static JsonObject ProjectObject(JsonObject source, PathNode node, string at)
    {
        var result = new JsonObject();
        foreach (var (key, child) in node.Children)
        {
            var path = $"{at}.{key}";
            if (Present(source[key], path) is not { } value)
            {
                // Explicit JSON null is passed on unchanged, so the API sees what the raw payload carried; an absent
                // field stays absent.
                if (source.ContainsKey(key))
                    result[key] = null;
                continue;
            }
            result[key] = child.IsArray ? ProjectArray(value, child, path) : ProjectValue(value, child, path);
        }
        return result;
    }

    private static JsonArray ProjectArray(JsonNode value, PathNode node, string at)
    {
        if (value is not JsonArray array)
            throw new RefusedPricingInputException(at, "is not a list");
        var result = new JsonArray();
        for (var index = 0; index < array.Count; index++)
        {
            var path = $"{at}[{index}]";
            if (Present(array[index], path) is not { } element)
                throw new RefusedPricingInputException(path, "is empty");
            result.Add(ProjectValue(element, node, path));
        }
        return result;
    }

    private static JsonNode ProjectValue(JsonNode value, PathNode node, string at)
    {
        if (value is JsonValue unknown && unknown.GetValueKind() == JsonValueKind.String && unknown.GetValue<string>() == UnknownValue)
            return UnknownValue;
        if (node.Kind is { } kind)
            return kind switch
            {
                Kind.PresenceOnly => value is JsonObject ? new JsonObject() : throw new RefusedPricingInputException(at, "is not an object"),
                Kind.CountOnly => value is JsonArray list
                    ? new JsonArray(list.Select(_ => (JsonNode?)new JsonObject()).ToArray())
                    : throw new RefusedPricingInputException(at, "is not a list"),
                _ when value is JsonArray list => new JsonArray(list.Select((item, index) =>
                    (JsonNode?)Checked(Present(item, $"{at}[{index}]") ?? throw new RefusedPricingInputException($"{at}[{index}]", "is empty"),
                        kind, $"{at}[{index}]")).ToArray()),
                _ => Checked(value, kind, at)
            };
        return value is JsonObject obj ? ProjectObject(obj, node, at) : throw new RefusedPricingInputException(at, "is not an object");
    }

    /// <summary>
    /// The node, or null when it is absent or JSON null; the caller decides (an allowlisted member passes an explicit
    /// null on unchanged). A secret on an allowlisted path cannot be priced, so it refuses the payload instead of
    /// silently becoming a missing value.
    /// </summary>
    private static JsonNode? Present(JsonNode? node, string at)
    {
        if (node is null)
            return null;
        if (IsSecret(node) || node is JsonValue masked && masked.GetValueKind() == JsonValueKind.String && masked.GetValue<string>() == MaskedSecret)
            throw new RefusedPricingInputException(at, "is a Pulumi secret and cannot be priced");
        return node;
    }

    /// <summary>The value, type-checked. A value that does not match refuses the payload.</summary>
    private static JsonValue Checked(JsonNode node, Kind kind, string at)
    {
        if (node is JsonValue value)
        {
            switch (value.GetValueKind())
            {
                case JsonValueKind.String:
                    var text = Text(value, at)!;
                    if (text == UnknownValue)
                        return JsonValue.Create(text);
                    if (kind switch
                        {
                            Kind.Token => TokenShape.IsMatch(text),
                            Kind.Location => LocationShape.IsMatch(text),
                            Kind.ResourcePath => text.Length <= 1024 && PathShape.IsMatch(text),
                            _ => false
                        })
                        return JsonValue.Create(text);
                    break;
                case JsonValueKind.Number when kind == Kind.Number:
                    if (value.TryGetValue<decimal>(out var number) && number is >= -1_000_000_000_000m and <= 1_000_000_000_000m)
                        return JsonValue.Create(number);
                    break;
                case JsonValueKind.True or JsonValueKind.False when kind == Kind.Bool:
                    return JsonValue.Create(value.GetValueKind() == JsonValueKind.True);
            }
        }
        throw new RefusedPricingInputException(at, $"is not a valid {KindName(kind)}");
    }

    private static string KindName(Kind kind) => kind switch
    {
        Kind.Token => "name or SKU token",
        Kind.Location => "region",
        Kind.ResourcePath => "resource path",
        Kind.Number => "number in range",
        Kind.Bool => "boolean",
        _ => "value"
    };

    /// <summary>The string value, checked for secret shapes; null for a non-string.</summary>
    private static string? Text(JsonNode? node, string at)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            return null;
        var text = value.GetValue<string>();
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


    /// <summary>A valid URN; a missing or malformed URN is an invalid resource identity and refuses the payload.</summary>
    private static string Urn(JsonNode? node, string at)
    {
        var urn = Text(node, at);
        if (urn is null || urn.Length > 1024)
            throw new RefusedPricingInputException(at, "is not a valid Pulumi URN");
        var parts = urn.Split("::");
        return parts.Length == 4 && parts[0].StartsWith("urn:pulumi:", StringComparison.Ordinal)
            && TokenShape.IsMatch(parts[0][11..]) && TokenShape.IsMatch(parts[1])
            && parts[2].Split('$').All(TypeShape.IsMatch) && TokenShape.IsMatch(parts[3])
            ? urn : throw new RefusedPricingInputException(at, "is not a valid Pulumi URN");
    }

    private static bool IsSecret(JsonNode node) => node is JsonObject obj && obj.ContainsKey(SecretSignatureKey);

    /// <summary>The resource type a URN names: the last segment of its type chain.</summary>
    private static string UrnType(string urn) => urn.Split("::")[2].Split('$')[^1];

    /// <summary>
    /// The stack itself and provider resources (type <c>pulumi:*</c>): never billable, never sent. Only called with a
    /// type that has been checked against the URN.
    /// </summary>
    private static bool IsPulumiInternalType(string type) => type.StartsWith("pulumi:", StringComparison.Ordinal);

    /// <summary>The allowlisted input paths (for tests that check nothing present on them is ever dropped).</summary>
    internal static IReadOnlyList<string> AllowlistedInputPaths => InputPaths.Select(p => p.Path).ToArray();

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

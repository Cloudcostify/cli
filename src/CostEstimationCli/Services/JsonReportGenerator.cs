using System.Text.Json;
using System.Text.Json.Serialization;
using CostEstimationCli.Models;

namespace CostEstimationCli.Services;

/// <summary>
/// Produces a versioned, machine-readable JSON report of a cost estimate for CI consumers.
/// </summary>
/// <remarks>
/// The report contains only what the estimation API returned: totals, per-resource monthly cost,
/// unsupported resources and the cost delta. It deliberately omits locations, resource-group and
/// server names. The estimate is a single point estimate; floor and ceiling are not provided by the
/// API and are therefore not invented (<c>estimateType</c> is <c>"point"</c>).
/// </remarks>
public sealed class JsonReportGenerator
{
    /// <summary>Schema version of the report. Increment on a breaking change.</summary>
    public const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Builds the JSON report text.</summary>
    /// <param name="estimate">The estimate returned by the API.</param>
    /// <param name="providerName">IaC provider used (for example <c>Pulumi</c>).</param>
    /// <param name="budget">Effective monthly budget, or null when none is set.</param>
    public string Generate(CostEstimateResponseModel estimate, string providerName, decimal? budget)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);

        var unsupportedSource = estimate.unsupportedResources is null
            ? new List<UnsupportedResource>()
            : estimate.unsupportedResources;
        var unsupported = unsupportedSource
            .Select(u => new JsonUnsupported(u.resourceName, u.resourceType))
            .ToList();

        var report = new JsonReport(
            SchemaVersion,
            "cloudcostify-cli",
            providerName,
            estimate.cloudProvider,
            estimate.currency,
            "point",
            new JsonCost(
                estimate.aggregateCosts.PerHour,
                estimate.aggregateCosts.PerDay,
                estimate.aggregateCosts.PerMonth,
                estimate.aggregateCosts.PerYear),
            CollectResources(estimate),
            unsupported,
            unsupported.Count == 0,
            budget.HasValue
                ? new JsonBudget(budget.Value, ExitPolicy.IsBudgetExceeded(estimate, budget))
                : null,
            estimate.Delta is { } delta
                ? new JsonDelta(delta.AddedMonthly, delta.SavedMonthly, delta.NetMonthly,
                    delta.CreatedCount, delta.DeletedCount, delta.UpdatedCount, delta.UnchangedCount)
                : null);

        return JsonSerializer.Serialize(report, Options);
    }

    private static List<JsonResource> CollectResources(CostEstimateResponseModel estimate)
    {
        var resources = new List<JsonResource>();

        foreach (var group in estimate.cloudResources)
        {
            resources.AddRange(group.aksManagedClusters.Select(r =>
                new JsonResource("aksManagedCluster", r.name, r.tier, r.aggregateAKSClusterCosts.PerMonth)));
            resources.AddRange(group.virtualMachines.Select(r =>
                new JsonResource("virtualMachine", r.name, r.virtualMachineSku.sku, r.aggregateVirtualMachineCosts.PerMonth)));
            resources.AddRange(group.virtualMachineScaleSets.Select(r =>
                new JsonResource("virtualMachineScaleSet", r.name, r.virtualMachineSku.sku, r.aggregateVirtualMachineScaleSetCosts.PerMonth)));
            resources.AddRange(group.sqlDatabases.Select(r =>
                new JsonResource("sqlDatabase", r.name, r.sqlDatabaseSku.sku, r.aggregateSqlDatabaseCosts.PerMonth)));
            resources.AddRange(group.sqlManagedInstances.Select(r =>
                new JsonResource("sqlManagedInstance", r.name, r.sqlManagedInstanceSku.sku, r.aggregateSqlManagedInstanceCosts.PerMonth)));
        }

        return resources;
    }

    private sealed record JsonReport(
        int SchemaVersion,
        string Tool,
        string Provider,
        string CloudProvider,
        string Currency,
        string EstimateType,
        JsonCost Cost,
        List<JsonResource> Resources,
        List<JsonUnsupported> UnsupportedResources,
        bool Complete,
        JsonBudget? Budget,
        JsonDelta? Delta);

    private sealed record JsonCost(decimal PerHour, decimal PerDay, decimal PerMonth, decimal PerYear);

    private sealed record JsonResource(string Kind, string Name, string? Sku, decimal PerMonth);

    private sealed record JsonUnsupported(string Name, string Type);

    private sealed record JsonBudget(decimal MonthlyLimit, bool Exceeded);

    private sealed record JsonDelta(
        decimal AddedMonthly,
        decimal SavedMonthly,
        decimal NetMonthly,
        int CreatedCount,
        int DeletedCount,
        int UpdatedCount,
        int UnchangedCount);
}

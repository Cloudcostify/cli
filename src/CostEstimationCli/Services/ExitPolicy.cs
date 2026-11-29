using CostEstimationCli.Models;

namespace CostEstimationCli.Services;

/// <summary>
/// Decides the process exit code after a successful estimate. Failing the pipeline is strictly opt-in
/// (<c>--fail-on-budget</c>, <c>--fail-on-unsupported</c>), so existing pipelines keep exit code 0.
/// </summary>
public static class ExitPolicy
{
    /// <summary>The estimate succeeded and no enabled policy was violated.</summary>
    public const int Success = 0;

    /// <summary>The CLI itself failed (unchanged from previous behaviour).</summary>
    public const int Error = 1;

    /// <summary>The monthly estimate exceeds the budget and <c>--fail-on-budget</c> was set.</summary>
    public const int BudgetExceededExitCode = 2;

    /// <summary>At least one resource could not be priced and <c>--fail-on-unsupported</c> was set.</summary>
    public const int UnsupportedExitCode = 3;

    /// <summary>True when a budget is set and the monthly estimate is strictly above it.</summary>
    public static bool IsBudgetExceeded(CostEstimateResponseModel estimate, decimal? budget)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        return budget.HasValue && estimate.aggregateCosts.PerMonth > budget.Value;
    }

    /// <summary>True when the API reported resources it could not price.</summary>
    public static bool HasUnsupported(CostEstimateResponseModel estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        return estimate.unsupportedResources is { Count: > 0 };
    }

    /// <summary>
    /// Returns the exit code. A budget breach takes precedence over unsupported resources when both
    /// policies are violated.
    /// </summary>
    public static int Evaluate(CostEstimateResponseModel estimate, decimal? budget, CiOptions options)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        ArgumentNullException.ThrowIfNull(options);

        if (options.FailOnBudget && IsBudgetExceeded(estimate, budget))
        {
            return BudgetExceededExitCode;
        }

        if (options.FailOnUnsupported && HasUnsupported(estimate))
        {
            return UnsupportedExitCode;
        }

        return Success;
    }
}

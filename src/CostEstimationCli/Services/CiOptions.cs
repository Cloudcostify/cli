namespace CostEstimationCli.Services;

/// <summary>
/// CI-oriented command-line options: a machine-readable JSON report and an opt-in exit policy.
/// Parsed separately from the existing options so established behaviour is unchanged.
/// </summary>
/// <param name="JsonOutputPath">File to write the JSON report to (<c>--out-json</c>), or null.</param>
/// <param name="FailOnBudget">Exit with <see cref="ExitPolicy.BudgetExceededExitCode"/> when the budget is exceeded.</param>
/// <param name="FailOnUnsupported">Exit with <see cref="ExitPolicy.UnsupportedExitCode"/> when any resource could not be priced.</param>
public sealed record CiOptions(string? JsonOutputPath, bool FailOnBudget, bool FailOnUnsupported)
{
    /// <summary>Parses the CI options from the raw arguments, ignoring everything else.</summary>
    public static CiOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? jsonPath = null;
        var failOnBudget = false;
        var failOnUnsupported = false;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--out-json" && i + 1 < args.Length)
            {
                jsonPath = args[i + 1];
                i++;
            }
            else if (args[i] == "--fail-on-budget")
            {
                failOnBudget = true;
            }
            else if (args[i] == "--fail-on-unsupported")
            {
                failOnUnsupported = true;
            }
        }

        return new CiOptions(jsonPath, failOnBudget, failOnUnsupported);
    }
}

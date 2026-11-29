using System.Text.Json;
using CostEstimationCli.Models;
using CostEstimationCli.Services;
using FluentAssertions;
using TUnit.Core;

namespace CostEstimationCli.Tests.Services;

public class CiReportingTests
{
    private static CostEstimateResponseModel Estimate(decimal perMonth, bool unsupported = false, bool withResources = true)
    {
        var estimate = new CostEstimateResponseModel
        {
            currency = "USD",
            cloudProvider = "Azure",
            aggregateCosts = new AggregateCost { PerHour = 1m, PerDay = 24m, PerMonth = perMonth, PerYear = perMonth * 12m },
        };

        if (withResources)
        {
            estimate.cloudResources.Add(new CloudResource
            {
                virtualMachines =
                {
                    new VirtualMachine
                    {
                        name = "res-vm-01",
                        location = "westeurope",
                        resourceGroupName = "[redacted]",
                        virtualMachineSku = new VirtualMachineSku { sku = "Standard_B2s" },
                        aggregateVirtualMachineCosts = new AggregateCost { PerMonth = 30m },
                    },
                },
                sqlDatabases =
                {
                    new SqlDatabase
                    {
                        name = "res-sql-01",
                        serverName = "server-should-not-leak",
                        sqlDatabaseSku = new SqlDatabaseSku { sku = "S0" },
                        aggregateSqlDatabaseCosts = new AggregateCost { PerMonth = 15m },
                    },
                },
            });
        }

        if (unsupported)
        {
            estimate.unsupportedResources = new List<UnsupportedResource>
            {
                new() { resourceName = "res-other-01", resourceType = "azure-native:something:Else" },
            };
        }

        return estimate;
    }

    // ---- CiOptions ----

    [Test]
    public void CiOptions_DefaultsAreOff()
    {
        var options = CiOptions.Parse(["--budget", "100", "--provider", "pulumi"]);

        options.JsonOutputPath.Should().BeNull();
        options.FailOnBudget.Should().BeFalse();
        options.FailOnUnsupported.Should().BeFalse();
    }

    [Test]
    public void CiOptions_ParsesAllFlags()
    {
        var options = CiOptions.Parse(["--out-json", "report.json", "--fail-on-budget", "--fail-on-unsupported"]);

        options.JsonOutputPath.Should().Be("report.json");
        options.FailOnBudget.Should().BeTrue();
        options.FailOnUnsupported.Should().BeTrue();
    }

    [Test]
    public void CiOptions_OutJsonWithoutAValue_IsIgnored()
    {
        CiOptions.Parse(["--out-json"]).JsonOutputPath.Should().BeNull();
    }

    // ---- ExitPolicy ----

    [Test]
    public void ExitPolicy_IsZeroByDefault_EvenWhenBudgetIsExceeded()
    {
        ExitPolicy.Evaluate(Estimate(500m, unsupported: true), 100m, CiOptions.Parse([])).Should().Be(ExitPolicy.Success);
    }

    [Test]
    public void ExitPolicy_FailOnBudget_ReturnsTwoOnlyWhenStrictlyAbove()
    {
        var options = CiOptions.Parse(["--fail-on-budget"]);

        ExitPolicy.Evaluate(Estimate(100.01m), 100m, options).Should().Be(ExitPolicy.BudgetExceededExitCode);
        ExitPolicy.Evaluate(Estimate(100m), 100m, options).Should().Be(ExitPolicy.Success);
        ExitPolicy.Evaluate(Estimate(100m), null, options).Should().Be(ExitPolicy.Success);
    }

    [Test]
    public void ExitPolicy_FailOnUnsupported_ReturnsThree()
    {
        var options = CiOptions.Parse(["--fail-on-unsupported"]);

        ExitPolicy.Evaluate(Estimate(10m, unsupported: true), null, options).Should().Be(ExitPolicy.UnsupportedExitCode);
        ExitPolicy.Evaluate(Estimate(10m), null, options).Should().Be(ExitPolicy.Success);
    }

    [Test]
    public void ExitPolicy_BudgetBreachTakesPrecedence()
    {
        var options = CiOptions.Parse(["--fail-on-budget", "--fail-on-unsupported"]);

        ExitPolicy.Evaluate(Estimate(500m, unsupported: true), 100m, options).Should().Be(ExitPolicy.BudgetExceededExitCode);
    }

    // ---- JsonReportGenerator ----

    [Test]
    public void JsonReport_HasTheVersionedShape()
    {
        var json = new JsonReportGenerator().Generate(Estimate(45m), "Pulumi", 100m);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.GetProperty("schemaVersion").GetInt32().Should().Be(JsonReportGenerator.SchemaVersion);
        root.GetProperty("provider").GetString().Should().Be("Pulumi");
        root.GetProperty("currency").GetString().Should().Be("USD");
        root.GetProperty("estimateType").GetString().Should().Be("point");
        root.GetProperty("cost").GetProperty("perMonth").GetDecimal().Should().Be(45m);
        root.GetProperty("complete").GetBoolean().Should().BeTrue();
        root.GetProperty("budget").GetProperty("exceeded").GetBoolean().Should().BeFalse();
        root.GetProperty("resources").GetArrayLength().Should().Be(2);
        root.GetProperty("delta").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Test]
    public void JsonReport_ExposesUnsupportedResources_AndIsNotComplete()
    {
        var json = new JsonReportGenerator().Generate(Estimate(45m, unsupported: true), "Pulumi", null);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.GetProperty("complete").GetBoolean().Should().BeFalse();
        root.GetProperty("unsupportedResources")[0].GetProperty("type").GetString().Should().Be("azure-native:something:Else");
        root.GetProperty("budget").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Test]
    public void JsonReport_FlagsABudgetBreach()
    {
        var json = new JsonReportGenerator().Generate(Estimate(500m), "Pulumi", 100m);
        using var doc = JsonDocument.Parse(json);

        doc.RootElement.GetProperty("budget").GetProperty("exceeded").GetBoolean().Should().BeTrue();
    }

    [Test]
    public void JsonReport_OmitsLocationsAndServerNames()
    {
        var json = new JsonReportGenerator().Generate(Estimate(45m), "Pulumi", null);

        json.Should().NotContain("westeurope").And.NotContain("server-should-not-leak").And.NotContain("[redacted]");
    }

    [Test]
    public void JsonReport_IncludesTheDelta_WhenPresent()
    {
        var estimate = Estimate(45m);
        estimate.Delta = new CostDelta { AddedMonthly = 50m, SavedMonthly = 5m, CreatedCount = 2 };

        var json = new JsonReportGenerator().Generate(estimate, "Pulumi", null);
        using var doc = JsonDocument.Parse(json);

        doc.RootElement.GetProperty("delta").GetProperty("netMonthly").GetDecimal().Should().Be(45m);
        doc.RootElement.GetProperty("delta").GetProperty("createdCount").GetInt32().Should().Be(2);
    }

    [Test]
    public void JsonReport_WithNoResources_IsStillValid()
    {
        var json = new JsonReportGenerator().Generate(Estimate(0m, withResources: false), "Pulumi", null);
        using var doc = JsonDocument.Parse(json);

        doc.RootElement.GetProperty("resources").GetArrayLength().Should().Be(0);
    }
}

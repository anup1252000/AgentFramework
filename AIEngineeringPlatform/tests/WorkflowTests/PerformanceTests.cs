using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using NBomber.Contracts.Stats;
using NBomber.CSharp;

namespace EngineeringPlatform.WorkflowTests;

/// <summary>
/// Executable NBomber load tests against the platform's operational endpoints, running entirely in-process via
/// <see cref="WebApplicationFactory{TEntryPoint}"/> in deterministic mock mode. These do not exercise any live
/// Postgres/RabbitMQ/Jira/Azure DevOps/GitHub service and are tuned for a short, CI-friendly duration while still
/// asserting a realistic throughput/latency bar for the dashboard and health endpoints.
/// </summary>
public sealed class PerformanceTests
{
    [Fact]
    public void Health_endpoint_sustains_load_within_latency_budget()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var scenario = Scenario.Create("health_check", async _ =>
        {
            using var response = await client.GetAsync("/health");
            return response.IsSuccessStatusCode ? Response.Ok() : Response.Fail(statusCode: response.StatusCode.ToString());
        })
        .WithoutWarmUp()
        .WithLoadSimulations(Simulation.Inject(rate: 20, interval: TimeSpan.FromSeconds(1), during: TimeSpan.FromSeconds(5)));

        var stats = NBomberRunner
            .RegisterScenarios(scenario)
            .WithoutReports()
            .Run();

        AssertHealthy(stats, "health_check");
    }

    [Fact]
    public void Dashboard_summary_endpoint_sustains_load_within_latency_budget()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "integration-test-key");

        var scenario = Scenario.Create("dashboard_summary", async _ =>
        {
            using var response = await client.GetAsync("/dashboard/summary");
            return response.IsSuccessStatusCode ? Response.Ok() : Response.Fail(statusCode: response.StatusCode.ToString());
        })
        .WithoutWarmUp()
        .WithLoadSimulations(Simulation.Inject(rate: 20, interval: TimeSpan.FromSeconds(1), during: TimeSpan.FromSeconds(5)));

        var stats = NBomberRunner
            .RegisterScenarios(scenario)
            .WithoutReports()
            .Run();

        AssertHealthy(stats, "dashboard_summary");
    }

    private static void AssertHealthy(NodeStats stats, string scenarioName)
    {
        var scenarioStats = stats.ScenarioStats.Single(s => s.ScenarioName == scenarioName);
        Assert.Equal(0, scenarioStats.Fail.Request.Count);
        Assert.True(scenarioStats.Ok.Request.Count > 0, "Expected at least one successful request.");
        Assert.True(scenarioStats.Ok.Latency.Percent95 < 1000,
            $"p95 latency {scenarioStats.Ok.Latency.Percent95}ms exceeded the 1000ms budget.");
    }

    private static WebApplicationFactory<Program> CreateFactory()
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Engineering:ApiKey"] = "integration-test-key",
                ["Engineering:Profile"] = "mock"
            })));
}

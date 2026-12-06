using System.Net;
using System.Security.Cryptography;
using System.Text;
using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Infrastructure;
using Microsoft.Extensions.Configuration;
using PactNet;

namespace EngineeringPlatform.WorkflowTests;

/// <summary>
/// Executable consumer-driven contract tests. Each test spins up a real local Pact mock HTTP server (no network
/// dependency) that asserts our provider classes send requests matching the published contract, then serves a
/// canned response. These do not call any live Jira/Azure DevOps/GitHub service.
/// </summary>
public sealed class PactContractTests
{
    private static readonly string PactDir = Path.Combine(AppContext.BaseDirectory, "pacts");

    [Fact]
    public async Task Azure_devops_work_item_creation_matches_provider_contract()
    {
        var pact = Pact.V3("EngineeringPlatform.Api", "AzureDevOpsRestApi", new PactConfig { PactDir = PactDir })
            .WithHttpInteractions();

        var workflowId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        const string externalKey = "story-contract-1";
        var tag = "EngineeringPlatform-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{workflowId:N}:{externalKey}"))).ToLowerInvariant()[..24];

        pact.UponReceiving("a WIQL search for an existing work item by idempotency tag")
            .Given("no work item exists with the idempotency tag")
            .WithRequest(HttpMethod.Post, "/Engineering/_apis/wit/wiql")
            .WithQuery("api-version", "7.1")
            .WithJsonBody(new { query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = 'Engineering' AND [System.Tags] CONTAINS '{tag}'" })
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(new { workItems = Array.Empty<object>() });

        pact.UponReceiving("a work item creation request")
            .Given("no work item exists with the idempotency tag")
            .WithRequest(HttpMethod.Patch, "/Engineering/_apis/wit/workitems/$Task")
            .WithQuery("api-version", "7.1")
            .WithJsonBody(new object[]
            {
                new { op = "add", path = "/fields/System.Title", value = "Implement login" },
                new { op = "add", path = "/fields/System.Description", value = "Add a secure login flow." },
                new { op = "add", path = "/fields/System.Tags", value = tag }
            })
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(new { id = 101 });

        await pact.VerifyAsync(async ctx =>
        {
            using var httpClient = new HttpClient();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Secrets:AzureDevOpsPat"] = "test-secret",
                ["Engineering:WorkManagement:AzureDevOps:OrganizationUrl"] = ctx.MockServerUri.ToString(),
                ["Engineering:WorkManagement:AzureDevOps:Project"] = "Engineering"
            }).Build();
            var provider = new AzureDevOpsProvider(httpClient, configuration);

            var workItemId = await provider.CreateWorkItemAsync(
                "Engineering",
                new WorkItemDefinition(externalKey, "task", "Implement login", "Add a secure login flow.", null, []),
                workflowId,
                CancellationToken.None);

            Assert.Equal("101", workItemId);
        });
    }

    [Fact]
    public async Task GitHub_pull_request_checks_matches_provider_contract()
    {
        var pact = Pact.V3("EngineeringPlatform.Api", "GitHubRestApi", new PactConfig { PactDir = PactDir })
            .WithHttpInteractions();

        pact.UponReceiving("a pull request lookup")
            .Given("the pull request exists with a completed, successful check run")
            .WithRequest(HttpMethod.Get, "/repos/acme/service/pulls/42")
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(new { head = new { sha = "abc123def456" } });

        pact.UponReceiving("a check-runs lookup for the pull request head commit")
            .Given("the pull request exists with a completed, successful check run")
            .WithRequest(HttpMethod.Get, "/repos/acme/service/commits/abc123def456/check-runs")
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithJsonBody(new
            {
                check_runs = new[]
                {
                    new { status = "completed", conclusion = "success" }
                }
            });

        await pact.VerifyAsync(async ctx =>
        {
            using var httpClient = new HttpClient { BaseAddress = ctx.MockServerUri };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Secrets:GitHubToken"] = "test-secret"
            }).Build();
            var provider = new GitHubRepositoryProvider(httpClient, configuration);

            var passed = await provider.GetPullRequestChecksPassedAsync("acme/service", 42, CancellationToken.None);

            Assert.True(passed);
        });
    }
}

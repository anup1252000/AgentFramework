using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace EngineeringPlatform.WorkflowTests;

public sealed class ApiWorkflowTests
{
    [Fact]
    public async Task Valid_submission_is_authenticated_idempotent_and_reports_simulated_evidence()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "integration-test-key");

        using var first = await SubmitAsync(client, "feature-request", "requirements.md", "text/markdown", "# Requirement\nBuild a safe feature.");
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var workflowId = firstBody.RootElement.GetProperty("workflowId").GetGuid();

        var awaitingApproval = await WaitForStateAsync(client, workflowId, "AwaitingApproval");
        awaitingApproval.Dispose();

        using var approvalLookup = await client.GetAsync($"/workflows/{workflowId}/approvals");
        Assert.Equal(HttpStatusCode.OK, approvalLookup.StatusCode);
        using var approvalBefore = JsonDocument.Parse(await approvalLookup.Content.ReadAsStringAsync());
        Assert.Equal("Pending", approvalBefore.RootElement.GetProperty("status").GetString());

        using var decision = await client.PostAsJsonAsync($"/workflows/{workflowId}/approvals", new { approve = true, decidedBy = "release-manager@example.com" });
        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);

        var status = await WaitForCompletionAsync(client, workflowId);
        Assert.Equal("Completed", status.RootElement.GetProperty("state").GetString());

        using var reportResponse = await client.GetAsync($"/workflows/{workflowId}/report");
        Assert.Equal(HttpStatusCode.OK, reportResponse.StatusCode);
        using var report = JsonDocument.Parse(await reportResponse.Content.ReadAsStringAsync());
        Assert.True(report.RootElement.GetProperty("simulated").GetBoolean());
        Assert.Equal("Simulated", report.RootElement.GetProperty("evidenceStatus").GetString());

        using var duplicate = await SubmitAsync(client, "feature-request", "requirements.md", "text/markdown", "# Requirement\nBuild a safe feature.");
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        using var duplicateBody = JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync());
        Assert.Equal(workflowId, duplicateBody.RootElement.GetProperty("workflowId").GetGuid());
        Assert.True(duplicateBody.RootElement.GetProperty("duplicate").GetBoolean());

        using var dashboard = await client.GetAsync("/dashboard/summary");
        Assert.Equal(HttpStatusCode.OK, dashboard.StatusCode);
        using var dashboardBody = JsonDocument.Parse(await dashboard.Content.ReadAsStringAsync());
        Assert.True(dashboardBody.RootElement.GetProperty("totalWorkflows").GetInt32() >= 1);
        Assert.True(dashboardBody.RootElement.GetProperty("countsByState").TryGetProperty("Completed", out _));
        Assert.Equal(0, dashboardBody.RootElement.GetProperty("pendingApprovals").GetInt32());

        using var completedList = await client.GetAsync("/dashboard/workflows?state=Completed");
        Assert.Equal(HttpStatusCode.OK, completedList.StatusCode);
        using var completedBody = JsonDocument.Parse(await completedList.Content.ReadAsStringAsync());
        Assert.True(completedBody.RootElement.GetArrayLength() >= 1);
        Assert.All(completedBody.RootElement.EnumerateArray(), item => Assert.Equal("Completed", item.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task Approval_decision_is_rejected_when_no_approval_is_pending()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "integration-test-key");

        using var response = await client.PostAsJsonAsync($"/workflows/{Guid.NewGuid()}/approvals", new { approve = true, decidedBy = "someone@example.com" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Duplicate_approval_decision_is_idempotent_and_conflicts()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "integration-test-key");

        using var first = await SubmitAsync(client, "approval-idempotency", "requirements.md", "text/markdown", "# Requirement\nBuild a safe feature.");
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var workflowId = firstBody.RootElement.GetProperty("workflowId").GetGuid();
        (await WaitForStateAsync(client, workflowId, "AwaitingApproval")).Dispose();

        using var firstDecision = await client.PostAsJsonAsync($"/workflows/{workflowId}/approvals", new { approve = true, decidedBy = "release-manager@example.com" });
        Assert.Equal(HttpStatusCode.OK, firstDecision.StatusCode);

        using var secondDecision = await client.PostAsJsonAsync($"/workflows/{workflowId}/approvals", new { approve = false, decidedBy = "someone-else@example.com" });
        Assert.Equal(HttpStatusCode.Conflict, secondDecision.StatusCode);

        var finalStatus = await WaitForCompletionAsync(client, workflowId);
        Assert.Equal("Completed", finalStatus.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Approval_rejection_fails_the_workflow_end_to_end()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "integration-test-key");

        using var first = await SubmitAsync(client, "approval-rejection", "requirements.md", "text/markdown", "# Requirement\nBuild a safe feature.");
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var workflowId = firstBody.RootElement.GetProperty("workflowId").GetGuid();
        (await WaitForStateAsync(client, workflowId, "AwaitingApproval")).Dispose();

        using var decision = await client.PostAsJsonAsync($"/workflows/{workflowId}/approvals", new { approve = false, decidedBy = "security-reviewer@example.com", reason = "Needs another look" });
        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);

        var status = await WaitForCompletionAsync(client, workflowId);
        Assert.Equal("Failed", status.RootElement.GetProperty("state").GetString());
        Assert.Equal("Needs another look", status.RootElement.GetProperty("failureReason").GetString());

        using var dashboard = await client.GetAsync("/dashboard/summary");
        Assert.Equal(HttpStatusCode.OK, dashboard.StatusCode);
        using var dashboardBody = JsonDocument.Parse(await dashboard.Content.ReadAsStringAsync());
        Assert.Contains(dashboardBody.RootElement.GetProperty("recentFailures").EnumerateArray(),
            item => item.GetProperty("workflowId").GetGuid() == workflowId);
    }

    [Fact]
    public async Task Workflow_endpoints_reject_requests_without_api_key()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove("X-Api-Key");

        using var response = await client.GetAsync($"/workflows/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Missing_api_key_configuration_fails_closed()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Engineering:Profile"] = "mock"
            })));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/workflows/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Oversized_idempotency_key_is_rejected()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "integration-test-key");

        using var response = await SubmitAsync(client, new string('k', 129), "valid.md", "text/markdown", "# requirement");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("empty.md", "text/markdown", "", HttpStatusCode.BadRequest)]
    [InlineData("unsupported.exe", "application/octet-stream", "content", HttpStatusCode.BadRequest)]
    [InlineData("malformed.pdf", "application/pdf", "%PDF-1.7 without an EOF marker", HttpStatusCode.BadRequest)]
    public async Task Invalid_uploads_are_rejected(string fileName, string contentType, string content, HttpStatusCode expected)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "integration-test-key");

        using var response = await SubmitAsync(client, null, fileName, contentType, content);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Upload_over_the_default_limit_is_rejected()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "integration-test-key");
        var overLimit = new string('a', 10 * 1024 * 1024 + 1);

        using var response = await SubmitAsync(client, null, "oversize.md", "text/markdown", overLimit);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory()
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Engineering:ApiKey"] = "integration-test-key",
                ["Engineering:Profile"] = "mock"
            })));

    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient client, string? idempotencyKey, string fileName, string contentType, string content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/workflows");
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "brd", fileName);
        request.Content = form;
        return await client.SendAsync(request);
    }

    private static async Task<JsonDocument> WaitForStateAsync(HttpClient client, Guid workflowId, string state)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await client.GetAsync($"/workflows/{workflowId}");
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                var status = JsonDocument.Parse(body);
                if (status.RootElement.GetProperty("state").GetString() == state) return status;
                status.Dispose();
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"Workflow {workflowId} did not reach state '{state}'.");
    }

    private static async Task<JsonDocument> WaitForCompletionAsync(HttpClient client, Guid workflowId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await client.GetAsync($"/workflows/{workflowId}");
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                var status = JsonDocument.Parse(body);
                if (status.RootElement.GetProperty("state").GetString() is "Completed" or "Failed") return status;
                status.Dispose();
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"Workflow {workflowId} did not reach a terminal state.");
    }
}

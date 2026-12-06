using System.Text.Json;
using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Infrastructure;
using EngineeringPlatform.Api.Workflow;
using MassTransit;

namespace EngineeringPlatform.Api.Workers;

public interface IExternalStageExecutor
{
    Task ExecuteAsync(WorkflowStageMessage job, CancellationToken cancellationToken);
}

public sealed class ExternalStageExecutor(
    AgentExecutionService agentExecution,
    IWorkflowStore store,
    IBrdTextExtractor textExtractor,
    IServiceCatalogProvider serviceCatalog,
    IArchitectureDocumentProvider architectureDocuments,
    IServiceDependencyAnalyzer dependencyAnalyzer,
    IRepositoryDiscoveryService repositoryDiscovery,
    IWorkManagementProvider workManagement,
    IRepositoryAdapter repository,
    ILocalVerificationExecutor localVerification,
    IPublishEndpoint publishEndpoint,
    IConfiguration configuration,
    ILogger<ExternalStageExecutor> logger) : IExternalStageExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task ExecuteAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        switch (job.Stage)
        {
            case "analyst":
                await RunAnalystAsync(job, cancellationToken);
                break;
            case "architect":
                await RunArchitectAsync(job, cancellationToken);
                break;
            case "agile":
                await RunAgileAsync(job, cancellationToken);
                break;
            case "work-items":
                await CreateWorkItemsAsync(job, cancellationToken);
                break;
            case "developer":
                await RunDeveloperAsync(job, cancellationToken);
                break;
            case "review":
                await RunReviewAsync(job, cancellationToken);
                break;
            case "test":
                await RunTestsAsync(job, cancellationToken);
                break;
            case "report":
                await CreateReportAsync(job, cancellationToken);
                break;
            default:
                throw new InvalidOperationException($"Unsupported external workflow stage '{job.Stage}'.");
        }
    }

    private async Task RunAnalystAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        var document = await store.GetDocumentAsync(job.CorrelationId, cancellationToken)
            ?? throw new InvalidDataException("The uploaded BRD could not be found.");
        var source = await textExtractor.ExtractAsync(document.FileName, document.ContentType, document.Content, cancellationToken);
        var input = JsonSerializer.Serialize(new { document.FileName, document.ContentType, brdText = source }, JsonOptions);
        var result = await ExecuteAgentAsync(job, "analyst", input, $"workflow:{job.CorrelationId}:brd", cancellationToken);
        await SaveAgentOutputAsync(job, "analysis", "analyst-result", result, cancellationToken);
        await publishEndpoint.Publish(new AnalystCompleted(job.CorrelationId, job.Attempt), cancellationToken);
    }

    private async Task RunArchitectAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        var analysis = await RequireArtifactAsync(job.CorrelationId, "analysis", "analyst-result", cancellationToken);
        var allServices = await serviceCatalog.GetServicesAsync(cancellationToken);
        var analysisOutput = DeserializeOutput(analysis.Content, "analyst");
        var impacted = await dependencyAnalyzer.GetImpactedServicesAsync(analysisOutput.AffectedServices, cancellationToken);
        var architectureDocuments = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in impacted)
            architectureDocuments[service.ServiceName] = await GetArchitectureDocumentAsync(service.ServiceName, cancellationToken);
        var input = JsonSerializer.Serialize(new { analystResult = analysisOutput, services = allServices, impactedServices = impacted, architectureDocuments }, JsonOptions);
        var result = await ExecuteAgentAsync(job, "architect", input, $"workflow:{job.CorrelationId}:analysis", cancellationToken);
        var output = DeserializeOutput(result.OutputJson, "architect");
        var names = output.AffectedServices.Concat(impacted.Select(service => service.ServiceName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var repositories = await repositoryDiscovery.FindRepositoriesAsync(names, cancellationToken);
        var enriched = output with { AffectedServices = names };
        await store.SaveArtifactAsync(job.CorrelationId, "architecture", "architecture-result", JsonSerializer.Serialize(new { result = enriched, repositories }, JsonOptions), false, cancellationToken);
        await publishEndpoint.Publish(new ArchitectCompleted(job.CorrelationId, job.Attempt), cancellationToken);
    }

    private async Task RunAgileAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        var analysis = await RequireArtifactAsync(job.CorrelationId, "analysis", "analyst-result", cancellationToken);
        var architecture = await RequireArtifactAsync(job.CorrelationId, "architecture", "architecture-result", cancellationToken);
        var input = JsonSerializer.Serialize(new { analystResult = analysis.Content, architectureResult = architecture.Content }, JsonOptions);
        var result = await ExecuteAgentAsync(job, "agile-master", input, $"workflow:{job.CorrelationId}:analysis+architecture", cancellationToken);
        var output = DeserializeOutput(result.OutputJson, "agile-master");
        ValidateWorkItems(output.WorkItems);
        await SaveAgentOutputAsync(job, "backlog", "backlog-result", result with { OutputJson = JsonSerializer.Serialize(output, JsonOptions) }, cancellationToken);
        await publishEndpoint.Publish(new BacklogCompleted(job.CorrelationId, job.Attempt), cancellationToken);
    }

    private async Task CreateWorkItemsAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        var backlogArtifact = await RequireArtifactAsync(job.CorrelationId, "backlog", "backlog-result", cancellationToken);
        var backlog = DeserializeOutput(backlogArtifact.Content, "agile-master");
        ValidateWorkItems(backlog.WorkItems);
        var project = workManagement.Provider switch
        {
            "jira" => configuration["Engineering:WorkManagement:Jira:ProjectKey"],
            "azure-devops" => configuration["Engineering:WorkManagement:AzureDevOps:Project"],
            _ => configuration["Engineering:WorkManagement:Project"]
        };
        if (string.IsNullOrWhiteSpace(project)) throw new InvalidOperationException("Configure the work-management project for the selected provider.");

        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in backlog.WorkItems)
            ids[item.ExternalKey] = await workManagement.CreateWorkItemAsync(project, new WorkItemDefinition(item.ExternalKey, item.Kind, item.Title, item.Description, item.ParentKey, item.DependsOnKeys), job.CorrelationId, cancellationToken);
        foreach (var item in backlog.WorkItems)
        {
            if (item.ParentKey is not null)
            {
                if (!ids.TryGetValue(item.ParentKey, out var parentId)) throw new InvalidDataException($"Work item '{item.ExternalKey}' references unknown parent '{item.ParentKey}'.");
                await workManagement.LinkParentAsync(ids[item.ExternalKey], parentId, cancellationToken);
            }
            foreach (var dependency in item.DependsOnKeys)
            {
                if (!ids.TryGetValue(dependency, out var predecessorId)) throw new InvalidDataException($"Work item '{item.ExternalKey}' references unknown dependency '{dependency}'.");
                await workManagement.LinkDependencyAsync(predecessorId, ids[item.ExternalKey], cancellationToken);
            }
        }
        var linkedItems = backlog.WorkItems.Select(item => new { item.ExternalKey, item.Kind, Id = ids[item.ExternalKey] }).ToArray();
        await store.SaveArtifactAsync(job.CorrelationId, "work-item", "work-items", JsonSerializer.Serialize(new { provider = workManagement.Provider, project, items = linkedItems }, JsonOptions), false, cancellationToken);
        await publishEndpoint.Publish(new WorkItemsCreated(job.CorrelationId, job.Attempt), cancellationToken);
    }

    private async Task RunDeveloperAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        var analysis = await RequireArtifactAsync(job.CorrelationId, "analysis", "analyst-result", cancellationToken);
        var architecture = await RequireArtifactAsync(job.CorrelationId, "architecture", "architecture-result", cancellationToken);
        var backlog = await RequireArtifactAsync(job.CorrelationId, "backlog", "backlog-result", cancellationToken);
        var workItems = await RequireArtifactAsync(job.CorrelationId, "work-item", "work-items", cancellationToken);
        var backlogOutput = DeserializeOutput(backlog.Content, "agile-master");
        var allowedServices = backlogOutput.WorkItems.SelectMany(item => item.AffectedServices)
            .Concat(backlogOutput.AffectedServices).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (allowedServices.Length == 0) throw new InvalidDataException("The assigned backlog does not identify any affected services.");
        var allowedRepositories = (await repositoryDiscovery.FindRepositoriesAsync(allowedServices, cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowedRepositories.Count == 0) throw new InvalidDataException("The service catalogue resolved no repositories for the assigned backlog.");
        var baseBranch = configuration["Engineering:GitHub:BaseBranch"] ?? "main";
        using var workItemJson = JsonDocument.Parse(workItems.Content);
        var workItemIds = workItemJson.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString() ?? throw new InvalidDataException("A provider work item ID is missing.")).ToArray();
        // Repositories are independent (no shared mutable state in the providers), so fetch their source snapshots concurrently.
        var snapshotResults = await Task.WhenAll(allowedRepositories.Select(async assignedRepository =>
        {
            var files = await repository.GetRepositoryContextAsync(assignedRepository, baseBranch, cancellationToken);
            if (files.Count == 0) throw new InvalidDataException($"No safe source files were available for assigned repository '{assignedRepository}'.");
            return (Repository: assignedRepository, Files: files);
        }));
        var sourceSnapshots = snapshotResults.ToDictionary(x => x.Repository, x => x.Files, StringComparer.OrdinalIgnoreCase);
        var reworkReason = string.IsNullOrWhiteSpace(job.Payload) ? null : job.Payload;
        var input = JsonSerializer.Serialize(new { analysis = analysis.Content, architecture = architecture.Content, backlog = backlog.Content, workItems = workItems.Content, allowedRepositories, sourceSnapshots, reworkReason }, JsonOptions);
        var result = await ExecuteAgentAsync(job, "developer", input, $"workflow:{job.CorrelationId}:assigned-work-items", cancellationToken);
        var proposal = DeserializeOutput(result.OutputJson, "developer");
        if (proposal.Changes.Count == 0) throw new InvalidDataException("Developer agent returned no explicit file-change proposal.");
        // Each repository group is independently branched, committed, and opened as its own pull request; providers are
        // stateless HttpClient wrappers, so applying unrelated repositories concurrently is safe and shortens wall-clock time.
        var repoGroups = proposal.Changes.GroupBy(change => change.Repository, StringComparer.OrdinalIgnoreCase).ToArray();
        var pullRequests = (await Task.WhenAll(repoGroups.Select(async repoGroup =>
        {
            if (!allowedRepositories.Contains(repoGroup.Key)) throw new UnauthorizedAccessException($"Developer proposed a change in unassigned repository '{repoGroup.Key}'.");
            var branch = await repository.CreateFeatureBranchAsync(repoGroup.Key, job.CorrelationId, job.Attempt, baseBranch, cancellationToken);
            foreach (var change in repoGroup)
            {
                if (string.IsNullOrWhiteSpace(change.Path) || string.IsNullOrWhiteSpace(change.Content))
                    throw new InvalidDataException("Developer proposals must include a file path and complete file content.");
                await repository.CommitFileAsync(repoGroup.Key, branch, change.Path, change.Content, change.CommitMessage, cancellationToken);
            }
            var pullRequestUrl = await repository.CreatePullRequestAsync(repoGroup.Key, branch, baseBranch,
                $"Engineering workflow {job.CorrelationId:N}",
                $"Automated draft generated for workflow {job.CorrelationId:D}. Work items: {string.Join(", ", backlogOutput.WorkItems.Select(item => item.ExternalKey))}.", cancellationToken);
            foreach (var workItemId in workItemIds)
                await workManagement.LinkReferenceAsync(workItemId, $"GitHub pull request for workflow {job.CorrelationId:N}", pullRequestUrl, cancellationToken);
            var verification = await localVerification.VerifyAsync(repoGroup.Key, branch, cancellationToken);
            return (object)new
            {
                repository = repoGroup.Key,
                branch,
                pullRequestUrl,
                files = repoGroup.Select(change => change.Path).ToArray(),
                localBuildTestPassed = verification.Passed,
                localBuildOutput = verification.BuildOutput,
                localTestOutput = verification.TestOutput,
                localVerificationError = verification.Error,
                evidenceSource = "Isolated dotnet build/test"
            };
        }))).ToList();
        var output = new { proposal.Summary, proposal.Findings, changes = proposal.Changes, pullRequests, simulated = false };
        await store.SaveArtifactAsync(job.CorrelationId, "developer", "developer-result", JsonSerializer.Serialize(output, JsonOptions), false, cancellationToken);
        await publishEndpoint.Publish(new DevelopmentCompleted(job.CorrelationId, job.Attempt), cancellationToken);
    }

    private async Task RunReviewAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        var developer = await RequireArtifactAsync(job.CorrelationId, "developer", "developer-result", cancellationToken);
        using var developerJson = JsonDocument.Parse(developer.Content);
        var pullRequests = developerJson.RootElement.GetProperty("pullRequests").EnumerateArray().ToArray();
        if (pullRequests.Length == 0) throw new InvalidDataException("There are no GitHub pull requests to review.");
        var diffs = new List<object>();
        foreach (var pullRequest in pullRequests)
        {
            var repositoryName = pullRequest.GetProperty("repository").GetString()!;
            var url = pullRequest.GetProperty("pullRequestUrl").GetString()!;
            var number = ParsePullRequestNumber(url);
            var diff = await repository.GetPullRequestDiffAsync(repositoryName, number, cancellationToken);
            if (string.IsNullOrWhiteSpace(diff)) throw new InvalidDataException($"GitHub returned an empty diff for pull request {url}.");
            diffs.Add(new { repository = repositoryName, pullRequestUrl = url, diff });
        }
        var result = await ExecuteAgentAsync(job, "code-reviewer", JsonSerializer.Serialize(new { diffs }, JsonOptions), $"workflow:{job.CorrelationId}:pull-request-diff", cancellationToken);
        var review = DeserializeOutput(result.OutputJson, "code-reviewer");
        await SaveAgentOutputAsync(job, "review", "code-review", result with { OutputJson = JsonSerializer.Serialize(review, JsonOptions) }, cancellationToken);
        if (review.Status.Equals("passed", StringComparison.OrdinalIgnoreCase) && review.Findings.Count == 0)
            await publishEndpoint.Publish(new CodeReviewPassed(job.CorrelationId, job.Attempt), cancellationToken);
        else
            await publishEndpoint.Publish(new CodeReviewFailed(job.CorrelationId, job.Attempt, JsonSerializer.Serialize(new { review.Summary, review.Findings }, JsonOptions)), cancellationToken);
    }

    private async Task RunTestsAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        var developer = await RequireArtifactAsync(job.CorrelationId, "developer", "developer-result", cancellationToken);
        using var developerJson = JsonDocument.Parse(developer.Content);
        var pullRequests = developerJson.RootElement.GetProperty("pullRequests").EnumerateArray().ToArray();
        if (pullRequests.Length == 0) throw new InvalidDataException("There are no GitHub pull requests with CI evidence.");
        var evidence = new List<object>();
        var allPassed = true;
        foreach (var pullRequest in pullRequests)
        {
            var repositoryName = pullRequest.GetProperty("repository").GetString()!;
            var url = pullRequest.GetProperty("pullRequestUrl").GetString()!;
            var passed = await repository.GetPullRequestChecksPassedAsync(repositoryName, ParsePullRequestNumber(url), cancellationToken);
            allPassed &= passed;
            var localPassed = pullRequest.TryGetProperty("localBuildTestPassed", out var localElement)
                && localElement.ValueKind == JsonValueKind.True;
            allPassed &= localPassed;
            evidence.Add(new
            {
                repository = repositoryName,
                pullRequestUrl = url,
                githubChecksPassed = passed,
                localBuildTestPassed = localPassed,
                evidenceSource = "GitHub check-runs API + isolated dotnet build/test"
            });
        }
        var workItems = await RequireArtifactAsync(job.CorrelationId, "work-item", "work-items", cancellationToken);
        using var workItemJson = JsonDocument.Parse(workItems.Content);
        var workItemIds = workItemJson.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString() ?? throw new InvalidDataException("A provider work item ID is missing.")).ToArray();
        foreach (var item in evidence)
        {
            var itemJson = JsonSerializer.SerializeToElement(item, JsonOptions);
            var prUrl = itemJson.GetProperty("pullRequestUrl").GetString()!;
            var checksUrl = new Uri(new Uri(prUrl.TrimEnd('/') + "/"), "checks").ToString();
            foreach (var workItemId in workItemIds)
                await workManagement.LinkReferenceAsync(workItemId, "GitHub CI test evidence", checksUrl, cancellationToken);
        }
        var analysis = await RequireArtifactAsync(job.CorrelationId, "analysis", "analyst-result", cancellationToken);
        var architecture = await RequireArtifactAsync(job.CorrelationId, "architecture", "architecture-result", cancellationToken);
        var testPlan = await ExecuteAgentAsync(job, "test-architect", JsonSerializer.Serialize(new
        {
            analystResult = analysis.Content,
            architectureResult = architecture.Content,
            pullRequests = evidence,
            instruction = "Create a test strategy and map criteria to the supplied actual GitHub CI evidence. Do not claim a test ran unless a successful check is listed."
        }, JsonOptions), $"workflow:{job.CorrelationId}:ci-evidence", cancellationToken);
        var testOutput = DeserializeOutput(testPlan.OutputJson, "test-architect");
        await store.SaveArtifactAsync(job.CorrelationId, "test", "test-result", JsonSerializer.Serialize(new { strategy = testOutput, evidence, actualCiPassed = allPassed }, JsonOptions), false, cancellationToken);
        if (allPassed)
            await publishEndpoint.Publish(new TestsPassed(job.CorrelationId, job.Attempt), cancellationToken);
        else
            await publishEndpoint.Publish(new TestsFailed(job.CorrelationId, job.Attempt, JsonSerializer.Serialize(evidence, JsonOptions)), cancellationToken);
    }

    private async Task CreateReportAsync(WorkflowStageMessage job, CancellationToken cancellationToken)
    {
        var document = await store.GetDocumentAsync(job.CorrelationId, cancellationToken)
            ?? throw new InvalidDataException("Original BRD reference is missing.");
        var report = new
        {
            workflowId = job.CorrelationId,
            originalBrd = new { document.FileName, document.ContentType, document.CreatedAt },
            requirements = await ReadArtifactContentAsync(job.CorrelationId, "analysis", "analyst-result", cancellationToken),
            architecture = await ReadArtifactContentAsync(job.CorrelationId, "architecture", "architecture-result", cancellationToken),
            workItems = await ReadArtifactContentAsync(job.CorrelationId, "work-item", "work-items", cancellationToken),
            pullRequests = await ReadArtifactContentAsync(job.CorrelationId, "developer", "developer-result", cancellationToken),
            codeReview = await ReadArtifactContentAsync(job.CorrelationId, "review", "code-review", cancellationToken),
            tests = await ReadArtifactContentAsync(job.CorrelationId, "test", "test-result", cancellationToken),
            agentExecutions = new
            {
                analyst = await ReadArtifactContentAsync(job.CorrelationId, "agent-execution", "analyst", cancellationToken),
                architect = await ReadArtifactContentAsync(job.CorrelationId, "agent-execution", "architect", cancellationToken),
                agileMaster = await ReadArtifactContentAsync(job.CorrelationId, "agent-execution", "agile-master", cancellationToken),
                developer = await ReadArtifactContentAsync(job.CorrelationId, "agent-execution", "developer", cancellationToken),
                codeReviewer = await ReadArtifactContentAsync(job.CorrelationId, "agent-execution", "code-reviewer", cancellationToken),
                testArchitect = await ReadArtifactContentAsync(job.CorrelationId, "agent-execution", "test-architect", cancellationToken)
            },
            status = "completed",
            evidenceStatus = "GitHub check-runs are measured CI evidence; agent analyses are advisory.",
            generatedAt = DateTimeOffset.UtcNow
        };
        await store.SaveArtifactAsync(job.CorrelationId, "report", "delivery-report", JsonSerializer.Serialize(report, JsonOptions), false, cancellationToken);
        await publishEndpoint.Publish(new WorkflowCompleted(job.CorrelationId, job.Attempt), cancellationToken);
        logger.LogInformation("Generated delivery report for workflow {WorkflowId}", job.CorrelationId);
    }

    private async Task<AgentExecutionResult> ExecuteAgentAsync(WorkflowStageMessage job, string role, string input, string reference, CancellationToken cancellationToken)
        => await agentExecution.ExecuteAsync(new AgentExecutionContext(job.CorrelationId, role, job.Attempt, input, reference), cancellationToken);

    private async Task SaveAgentOutputAsync(WorkflowStageMessage job, string type, string name, AgentExecutionResult result, CancellationToken cancellationToken)
        => await store.SaveArtifactAsync(job.CorrelationId, type, name, result.OutputJson, false, cancellationToken);

    private async Task<WorkflowArtifact> RequireArtifactAsync(Guid workflowId, string type, string name, CancellationToken cancellationToken)
        => await store.GetArtifactAsync(workflowId, type, name, cancellationToken)
            ?? throw new InvalidDataException($"Required stage output '{type}/{name}' is missing for workflow {workflowId}.");

    private Task<string?> GetArchitectureDocumentAsync(string serviceName, CancellationToken cancellationToken)
        => architectureDocuments.GetArchitectureDocumentAsync(serviceName, cancellationToken);

    private async Task<string?> ReadArtifactContentAsync(Guid workflowId, string type, string name, CancellationToken cancellationToken)
        => (await store.GetArtifactAsync(workflowId, type, name, cancellationToken))?.Content;

    private static AgentStructuredOutput DeserializeOutput(string json, string role)
    {
        var output = JsonSerializer.Deserialize<AgentStructuredOutput>(json, JsonOptions)
            ?? throw new InvalidDataException($"Agent '{role}' returned invalid structured JSON.");
        if (string.IsNullOrWhiteSpace(output.Summary)) throw new InvalidDataException($"Agent '{role}' output is missing summary.");
        return output;
    }

    private static void ValidateWorkItems(IReadOnlyList<AgentWorkItem> items)
    {
        if (items.Count == 0) throw new InvalidDataException("Agile Master returned no work items.");
        if (items.Any(item => string.IsNullOrWhiteSpace(item.ExternalKey) || string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.Kind)))
            throw new InvalidDataException("Each work item requires a stable external key, kind and title.");
        if (items.Select(item => item.ExternalKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            throw new InvalidDataException("Agile Master returned duplicate external work-item keys.");
    }

    private static int ParsePullRequestNumber(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw new InvalidDataException("GitHub returned an invalid pull request URL.");
        var lastSegment = uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault();
        return int.TryParse(lastSegment, out var number) && number > 0 ? number : throw new InvalidDataException("Could not parse pull request number from its URL.");
    }
}

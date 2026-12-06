using System.Text.Json;
using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Infrastructure;
using EngineeringPlatform.Api.Workflow;
using MassTransit;

namespace EngineeringPlatform.Api.Workers;

public sealed class WorkflowFailureReportConsumer(IWorkflowStore store) : IConsumer<WorkflowFailed>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task Consume(ConsumeContext<WorkflowFailed> context)
    {
        var workflowId = context.Message.CorrelationId;
        var report = new
        {
            workflowId,
            status = "failed",
            failureReason = context.Message.Reason,
            originalBrd = (await store.GetDocumentAsync(workflowId, context.CancellationToken)) is { } document
                ? new { document.FileName, document.ContentType, document.CreatedAt }
                : null,
            requirements = await ReadArtifactAsync(workflowId, "analysis", "analyst-result", context.CancellationToken),
            architecture = await ReadArtifactAsync(workflowId, "architecture", "architecture-result", context.CancellationToken),
            workItems = await ReadArtifactAsync(workflowId, "work-item", "work-items", context.CancellationToken),
            developer = await ReadArtifactAsync(workflowId, "developer", "developer-result", context.CancellationToken),
            codeReview = await ReadArtifactAsync(workflowId, "review", "code-review", context.CancellationToken),
            tests = await ReadArtifactAsync(workflowId, "test", "test-result", context.CancellationToken),
            generatedAt = DateTimeOffset.UtcNow
        };
        await store.SaveArtifactAsync(workflowId, "report", "delivery-report", JsonSerializer.Serialize(report, JsonOptions), false, context.CancellationToken);
        if (store is InMemoryWorkflowStore inMemoryStore)
            inMemoryStore.SetStatus(workflowId, "Failed", context.Message.Attempt, 0, 0, context.Message.Reason);
    }

    private async Task<string?> ReadArtifactAsync(Guid workflowId, string type, string name, CancellationToken cancellationToken)
        => (await store.GetArtifactAsync(workflowId, type, name, cancellationToken))?.Content;
}

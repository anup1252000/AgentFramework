using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Infrastructure;
using EngineeringPlatform.Api.Workflow;
using MassTransit;

namespace EngineeringPlatform.Api.Workers;

/// <summary>
/// Reacts to <see cref="TestsPassed"/> alongside the saga's own transition into AwaitingApproval.
/// Persists the pending approval record (durable in PostgreSQL, in-memory in mock mode) so operators
/// can discover and decide on the release/security gate through the approvals API, and keeps the
/// deterministic mock-mode status projection in sync with the saga state.
/// </summary>
public sealed class ApprovalGateConsumer(IWorkflowStore store, IConfiguration configuration) : IConsumer<TestsPassed>
{
    public async Task Consume(ConsumeContext<TestsPassed> context)
    {
        var workflowId = context.Message.CorrelationId;
        var attempt = context.Message.Attempt;
        var status = await store.GetStatusAsync(workflowId, context.CancellationToken);
        if (status is null || status.Attempt != attempt || status.State is "Completed" or "Failed") return;
        var simulated = !string.Equals(configuration["Engineering:Profile"]?.Trim(), "external", StringComparison.OrdinalIgnoreCase);
        await store.RequestApprovalAsync(workflowId, attempt, context.CancellationToken);
        await store.AuditAsync(workflowId, "approval-requested", $"Workflow attempt {attempt} is awaiting human approval before reporting.", simulated, context.CancellationToken);
        if (store is InMemoryWorkflowStore inMemoryStore)
            inMemoryStore.SetStatus(workflowId, "AwaitingApproval", attempt, 0, 0, null);
    }
}

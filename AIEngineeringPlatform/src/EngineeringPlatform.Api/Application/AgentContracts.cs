namespace EngineeringPlatform.Api.Application;

public interface IAgentSpecialist
{
    string Specialist { get; }
    Task<AgentResult> ExecuteAsync(Guid workflowId, int attempt, CancellationToken cancellationToken);
}

public sealed record AgentResult(bool Passed, string Output, IReadOnlyList<string> Findings, bool Simulated);

public interface IStageQueue
{
    ValueTask EnqueueAsync(WorkflowStageMessage message, CancellationToken cancellationToken);
    ValueTask<WorkflowStageMessage?> DequeueAsync(CancellationToken cancellationToken);
    ValueTask RenewLeaseAsync(WorkflowStageMessage message, CancellationToken cancellationToken);
    ValueTask CompleteAsync(WorkflowStageMessage message, CancellationToken cancellationToken);
    ValueTask<bool> FailAsync(WorkflowStageMessage message, string error, CancellationToken cancellationToken);
}

public sealed record WorkflowStageMessage(Guid JobId, Guid CorrelationId, int Attempt, string Stage, string Payload, int DeliveryCount = 0);

public sealed class SpecialistOptions
{
    public const string Section = "Agents";
    public string DefaultProvider { get; init; } = "mock";
    public Dictionary<string, string> Providers { get; init; } = new();
}

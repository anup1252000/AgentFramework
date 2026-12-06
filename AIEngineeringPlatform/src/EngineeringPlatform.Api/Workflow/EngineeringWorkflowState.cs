using MassTransit;

namespace EngineeringPlatform.Api.Workflow;

public sealed class EngineeringWorkflowState : SagaStateMachineInstance
{
    public Guid CorrelationId { get; set; }
    public string CurrentState { get; set; } = null!;
    public int Attempt { get; set; }
    public int ReviewRetries { get; set; }
    public int TestRetries { get; set; }
    public int MaxReviewRetries { get; set; }
    public int MaxTestRetries { get; set; }
    public string? FailureReason { get; set; }
}

namespace EngineeringPlatform.Api.Workflow;

public interface IWorkflowMessage
{
    Guid CorrelationId { get; }
    int Attempt { get; }
}

public record StartEngineeringWorkflow(Guid CorrelationId, int MaxReviewRetries, int MaxTestRetries);
public record StartAnalystCommand(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record RunArchitectCommand(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record RunAgileMasterCommand(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record CreateWorkItemsCommand(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record RunDeveloperCommand(Guid CorrelationId, int Attempt, string? ReworkReason = null) : IWorkflowMessage;
public record RunCodeReviewCommand(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record RunTestArchitectCommand(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record GenerateDeliveryReportCommand(Guid CorrelationId, int Attempt) : IWorkflowMessage;

public record AnalystCompleted(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record ArchitectCompleted(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record BacklogCompleted(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record WorkItemsCreated(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record DevelopmentCompleted(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record CodeReviewPassed(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record CodeReviewFailed(Guid CorrelationId, int Attempt, string Findings) : IWorkflowMessage;
public record TestsPassed(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record TestsFailed(Guid CorrelationId, int Attempt, string Defects) : IWorkflowMessage;
public record ApprovalGranted(Guid CorrelationId, int Attempt, string ApprovedBy, string? Reason) : IWorkflowMessage;
public record ApprovalRejected(Guid CorrelationId, int Attempt, string RejectedBy, string? Reason) : IWorkflowMessage;
public record WorkflowCompleted(Guid CorrelationId, int Attempt) : IWorkflowMessage;
public record WorkflowFailed(Guid CorrelationId, int Attempt, string Reason) : IWorkflowMessage;

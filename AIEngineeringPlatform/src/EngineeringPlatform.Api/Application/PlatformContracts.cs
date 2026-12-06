using MassTransit;

namespace EngineeringPlatform.Api.Application;

public sealed record WorkflowDocument(Guid Id, Guid WorkflowId, string FileName, string ContentType, byte[] Content, DateTimeOffset CreatedAt);
public sealed record WorkflowArtifact(Guid Id, Guid WorkflowId, string Type, string Name, string Content, bool Simulated, DateTimeOffset CreatedAt);
public sealed record WorkflowAuditEntry(Guid Id, Guid WorkflowId, string Action, string Details, bool Simulated, DateTimeOffset CreatedAt);
public sealed record WorkflowStatusDto(Guid WorkflowId, string State, int Attempt, int ReviewRetries, int TestRetries, string? FailureReason, DateTimeOffset UpdatedAt);
public sealed record DeliveryReportDto(Guid WorkflowId, string Report, bool Simulated, string EvidenceStatus, IReadOnlyList<string> Findings);
public sealed record WorkflowSubmissionResult(Guid WorkflowId, bool Duplicate);

/// <summary>Status of a persisted human approval gate for a workflow. "Pending" awaits a decision; "Approved"/"Rejected" are terminal and idempotent.</summary>
public sealed record ApprovalRecordDto(Guid WorkflowId, int Attempt, string Status, DateTimeOffset RequestedAt, string? DecidedBy, string? Reason, DateTimeOffset? DecidedAt);

public enum ApprovalDecisionOutcome { NotRequested, Decided, AlreadyDecided }

public sealed record ApprovalDecisionResult(ApprovalDecisionOutcome Outcome, ApprovalRecordDto? Record);

/// <summary>Lightweight projection of a workflow used by the operational dashboard; avoids loading full artifacts/audit history.</summary>
public sealed record WorkflowSummaryDto(Guid WorkflowId, string State, int Attempt, string? FailureReason, DateTimeOffset UpdatedAt);

/// <summary>Request body for the human approval decision endpoint.</summary>
public sealed record ApprovalDecisionRequest(bool? Approve, string? DecidedBy, string? Reason);

/// <summary>Aggregated counts for the operational dashboard summary endpoint.</summary>
public sealed record DashboardSummaryDto(int TotalWorkflows, IReadOnlyDictionary<string, int> CountsByState, int PendingApprovals, IReadOnlyList<WorkflowSummaryDto> RecentFailures);

public interface IWorkflowStore
{
    Task<WorkflowSubmissionResult> CreateAsync(string fileName, string contentType, byte[] content, string? idempotencyKey, int maxReviewRetries, int maxTestRetries, IPublishEndpoint publishEndpoint, CancellationToken cancellationToken);
    Task<WorkflowStatusDto?> GetStatusAsync(Guid workflowId, CancellationToken cancellationToken);
    Task<DeliveryReportDto?> GetReportAsync(Guid workflowId, CancellationToken cancellationToken);
    Task<WorkflowDocument?> GetDocumentAsync(Guid workflowId, CancellationToken cancellationToken);
    Task<WorkflowArtifact?> GetArtifactAsync(Guid workflowId, string type, string name, CancellationToken cancellationToken);
    Task SaveArtifactAsync(Guid workflowId, string type, string name, string content, bool simulated, CancellationToken cancellationToken);
    Task AuditAsync(Guid workflowId, string action, string details, bool simulated, CancellationToken cancellationToken);

    /// <summary>Records that a workflow attempt has reached the human approval gate. Idempotent per workflow: re-requesting resets a still-pending record to the latest attempt.</summary>
    Task RequestApprovalAsync(Guid workflowId, int attempt, CancellationToken cancellationToken);
    Task<ApprovalRecordDto?> GetApprovalAsync(Guid workflowId, CancellationToken cancellationToken);
    /// <summary>Applies a human decision. First writer wins: once a decision is recorded, subsequent calls (any decision) return <see cref="ApprovalDecisionOutcome.AlreadyDecided"/> without publishing another event.</summary>
    Task<ApprovalDecisionResult> DecideApprovalAsync(Guid workflowId, bool approve, string decidedBy, string? reason, IPublishEndpoint publishEndpoint, CancellationToken cancellationToken);
    /// <summary>Lists all known workflows for the operational dashboard. Returns an in-memory snapshot; callers aggregate as needed.</summary>
    Task<IReadOnlyList<WorkflowSummaryDto>> ListWorkflowsAsync(CancellationToken cancellationToken);
}

public sealed record PlatformProfile(string Name, bool Mock, bool RequireCredentials);

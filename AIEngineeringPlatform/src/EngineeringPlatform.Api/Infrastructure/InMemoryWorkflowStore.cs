using System.Collections.Concurrent;
using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Workflow;
using MassTransit;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class InMemoryWorkflowStore : IWorkflowStore
{
    private readonly ConcurrentDictionary<Guid, WorkflowStatusDto> _status = new();
    private readonly ConcurrentDictionary<Guid, WorkflowDocument> _documents = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<WorkflowArtifactDto>> _artifacts = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<WorkflowAuditEntry>> _audits = new();
    private readonly ConcurrentDictionary<Guid, ApprovalRecordDto> _approvals = new();
    private readonly Dictionary<string, Guid> _submissionsByIdempotencyKey = new(StringComparer.Ordinal);
    private readonly object _submissionLock = new();
    private readonly object _approvalLock = new();

    private sealed record WorkflowArtifactDto(string Type, string Name, string Content, bool Simulated, DateTimeOffset CreatedAt);

    public async Task<WorkflowSubmissionResult> CreateAsync(string fileName, string contentType, byte[] content, string? idempotencyKey, int maxReviewRetries, int maxTestRetries, IPublishEndpoint publishEndpoint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WorkflowSubmissionResult submission;
        lock (_submissionLock)
        {
            if (idempotencyKey is not null && _submissionsByIdempotencyKey.TryGetValue(idempotencyKey, out var existing))
                return new WorkflowSubmissionResult(existing, true);

            var id = Guid.NewGuid();
            var createdAt = DateTimeOffset.UtcNow;
            _status[id] = new WorkflowStatusDto(id, "Analysing", 0, 0, 0, null, createdAt);
            _documents[id] = new WorkflowDocument(Guid.NewGuid(), id, fileName, contentType, content.ToArray(), createdAt);
            _artifacts[id] = new ConcurrentQueue<WorkflowArtifactDto>();
            _audits[id] = new ConcurrentQueue<WorkflowAuditEntry>();
            if (idempotencyKey is not null) _submissionsByIdempotencyKey[idempotencyKey] = id;
            submission = new WorkflowSubmissionResult(id, false);
        }

        try
        {
            await publishEndpoint.Publish(new StartEngineeringWorkflow(submission.WorkflowId, maxReviewRetries, maxTestRetries), cancellationToken);
            return submission;
        }
        catch
        {
            lock (_submissionLock)
            {
                _status.TryRemove(submission.WorkflowId, out _);
                _documents.TryRemove(submission.WorkflowId, out _);
                _artifacts.TryRemove(submission.WorkflowId, out _);
                _audits.TryRemove(submission.WorkflowId, out _);
                if (idempotencyKey is not null) _submissionsByIdempotencyKey.Remove(idempotencyKey);
            }
            throw;
        }
    }

    public Task<WorkflowStatusDto?> GetStatusAsync(Guid workflowId, CancellationToken cancellationToken)
        => Task.FromResult(_status.TryGetValue(workflowId, out var status) ? status : null);

    public Task<DeliveryReportDto?> GetReportAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        if (!_artifacts.TryGetValue(workflowId, out var artifacts)) return Task.FromResult<DeliveryReportDto?>(null);
        var report = artifacts.Where(x => x.Type == "report").LastOrDefault();
        if (report is null) return Task.FromResult<DeliveryReportDto?>(null);
        var findings = artifacts.Where(x => x.Type == "finding").Select(x => x.Content).Distinct().ToArray();
        return Task.FromResult<DeliveryReportDto?>(new DeliveryReportDto(workflowId, report.Content, report.Simulated, report.Simulated ? "Simulated" : "Measured", findings));
    }

    public Task<WorkflowDocument?> GetDocumentAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_documents.TryGetValue(workflowId, out var document)
            ? document with { Content = document.Content.ToArray() }
            : null);
    }

    public Task<WorkflowArtifact?> GetArtifactAsync(Guid workflowId, string type, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var artifact = _artifacts.TryGetValue(workflowId, out var queue)
            ? queue.LastOrDefault(x => x.Type == type && x.Name == name)
            : null;
        return Task.FromResult(artifact is null ? null : new WorkflowArtifact(Guid.Empty, workflowId, artifact.Type, artifact.Name, artifact.Content, artifact.Simulated, artifact.CreatedAt));
    }

    public Task SaveArtifactAsync(Guid workflowId, string type, string name, string content, bool simulated, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queue = _artifacts.GetOrAdd(workflowId, _ => new ConcurrentQueue<WorkflowArtifactDto>());
        queue.Enqueue(new WorkflowArtifactDto(type, name, content, simulated, DateTimeOffset.UtcNow));
        return Task.CompletedTask;
    }

    public Task AuditAsync(Guid workflowId, string action, string details, bool simulated, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var audit = _audits.GetOrAdd(workflowId, _ => new ConcurrentQueue<WorkflowAuditEntry>());
        audit.Enqueue(new WorkflowAuditEntry(Guid.NewGuid(), workflowId, action, details, simulated, DateTimeOffset.UtcNow));
        return Task.CompletedTask;
    }

    public void SetStatus(Guid workflowId, string state, int attempt, int reviewRetries, int testRetries, string? failureReason)
        => _status[workflowId] = new WorkflowStatusDto(workflowId, state, attempt, reviewRetries, testRetries, failureReason, DateTimeOffset.UtcNow);

    public Task RequestApprovalAsync(Guid workflowId, int attempt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_approvalLock)
        {
            if (_approvals.TryGetValue(workflowId, out var existing) && existing.Status != "Pending") return Task.CompletedTask;
            _approvals[workflowId] = new ApprovalRecordDto(workflowId, attempt, "Pending", DateTimeOffset.UtcNow, null, null, null);
        }
        return Task.CompletedTask;
    }

    public Task<ApprovalRecordDto?> GetApprovalAsync(Guid workflowId, CancellationToken cancellationToken)
        => Task.FromResult(_approvals.TryGetValue(workflowId, out var approval) ? approval : null);

    public async Task<ApprovalDecisionResult> DecideApprovalAsync(Guid workflowId, bool approve, string decidedBy, string? reason, IPublishEndpoint publishEndpoint, CancellationToken cancellationToken)
    {
        ApprovalRecordDto decided;
        lock (_approvalLock)
        {
            if (!_approvals.TryGetValue(workflowId, out var current))
                return new ApprovalDecisionResult(ApprovalDecisionOutcome.NotRequested, null);
            if (current.Status != "Pending")
                return new ApprovalDecisionResult(ApprovalDecisionOutcome.AlreadyDecided, current);

            decided = current with { Status = approve ? "Approved" : "Rejected", DecidedBy = decidedBy, Reason = reason, DecidedAt = DateTimeOffset.UtcNow };
            _approvals[workflowId] = decided;
        }

        if (approve)
            await publishEndpoint.Publish(new ApprovalGranted(workflowId, decided.Attempt, decidedBy, reason), cancellationToken);
        else
            await publishEndpoint.Publish(new ApprovalRejected(workflowId, decided.Attempt, decidedBy, reason), cancellationToken);
        return new ApprovalDecisionResult(ApprovalDecisionOutcome.Decided, decided);
    }

    public Task<IReadOnlyList<WorkflowSummaryDto>> ListWorkflowsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<WorkflowSummaryDto> summaries = _status.Values
            .Select(x => new WorkflowSummaryDto(x.WorkflowId, x.State, x.Attempt, x.FailureReason, x.UpdatedAt))
            .ToArray();
        return Task.FromResult(summaries);
    }
}

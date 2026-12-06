using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Workflow;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class PostgresWorkflowStore : IWorkflowStore
{
    private readonly EngineeringDbContext _db;
    public PostgresWorkflowStore(EngineeringDbContext db) => _db = db;

    public async Task<WorkflowSubmissionResult> CreateAsync(string fileName, string contentType, byte[] content, string? idempotencyKey, int maxReviewRetries, int maxTestRetries, IPublishEndpoint publishEndpoint, CancellationToken cancellationToken)
    {
        if (idempotencyKey is not null)
        {
            var existing = await _db.Documents.AsNoTracking()
                .Where(x => x.IdempotencyKey == idempotencyKey)
                .Select(x => (Guid?)x.WorkflowId)
                .SingleOrDefaultAsync(cancellationToken);
            if (existing is Guid existingId) return new WorkflowSubmissionResult(existingId, true);
        }

        var id = Guid.NewGuid();
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        _db.Documents.Add(new WorkflowDocumentEntity
        {
            Id = Guid.NewGuid(), WorkflowId = id, FileName = fileName, ContentType = contentType,
            Content = content, IdempotencyKey = idempotencyKey, CreatedAt = DateTimeOffset.UtcNow
        });
        try
        {
            await publishEndpoint.Publish(new StartEngineeringWorkflow(id, maxReviewRetries, maxTestRetries), cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new WorkflowSubmissionResult(id, false);
        }
        catch (DbUpdateException) when (idempotencyKey is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            _db.ChangeTracker.Clear();
            var existing = await _db.Documents.AsNoTracking()
                .Where(x => x.IdempotencyKey == idempotencyKey)
                .Select(x => (Guid?)x.WorkflowId)
                .SingleOrDefaultAsync(cancellationToken);
            if (existing is Guid existingId) return new WorkflowSubmissionResult(existingId, true);
            throw;
        }
    }

    public async Task<WorkflowStatusDto?> GetStatusAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var state = await _db.Workflows.AsNoTracking().SingleOrDefaultAsync(x => x.CorrelationId == workflowId, cancellationToken);
        if (state is not null)
            return new WorkflowStatusDto(state.CorrelationId, state.CurrentState, state.Attempt, state.ReviewRetries, state.TestRetries, state.FailureReason, DateTimeOffset.UtcNow);

        var submission = await _db.Documents.AsNoTracking().SingleOrDefaultAsync(x => x.WorkflowId == workflowId, cancellationToken);
        return submission is null
            ? null
            : new WorkflowStatusDto(workflowId, "Queued", 0, 0, 0, null, submission.CreatedAt);
    }

    public async Task<DeliveryReportDto?> GetReportAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var report = await _db.Artifacts.AsNoTracking().Where(x => x.WorkflowId == workflowId && x.Type == "report").OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (report is null) return null;
        var findings = await _db.Artifacts.AsNoTracking().Where(x => x.WorkflowId == workflowId && x.Type == "finding").Select(x => x.Content).Distinct().ToArrayAsync(cancellationToken);
        return new DeliveryReportDto(workflowId, report.Content, report.Simulated, report.Simulated ? "Simulated" : "Measured", findings);
    }

    public async Task<WorkflowDocument?> GetDocumentAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var entity = await _db.Documents.AsNoTracking().SingleOrDefaultAsync(x => x.WorkflowId == workflowId, cancellationToken);
        return entity is null ? null : new WorkflowDocument(entity.Id, entity.WorkflowId, entity.FileName, entity.ContentType, entity.Content, entity.CreatedAt);
    }

    public async Task<WorkflowArtifact?> GetArtifactAsync(Guid workflowId, string type, string name, CancellationToken cancellationToken)
    {
        var entity = await _db.Artifacts.AsNoTracking()
            .Where(x => x.WorkflowId == workflowId && x.Type == type && x.Name == name)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return entity is null ? null : new WorkflowArtifact(entity.Id, entity.WorkflowId, entity.Type, entity.Name, entity.Content, entity.Simulated, entity.CreatedAt);
    }

    public async Task SaveArtifactAsync(Guid workflowId, string type, string name, string content, bool simulated, CancellationToken cancellationToken)
    {
        _db.Artifacts.Add(new WorkflowArtifactEntity { Id = Guid.NewGuid(), WorkflowId = workflowId, Type = type, Name = name, Content = content, Simulated = simulated, CreatedAt = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task AuditAsync(Guid workflowId, string action, string details, bool simulated, CancellationToken cancellationToken)
    {
        _db.AuditEntries.Add(new WorkflowAuditEntity { Id = Guid.NewGuid(), WorkflowId = workflowId, Action = action, Details = details, Simulated = simulated, CreatedAt = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task RequestApprovalAsync(Guid workflowId, int attempt, CancellationToken cancellationToken)
    {
        var existing = await _db.Approvals.SingleOrDefaultAsync(x => x.WorkflowId == workflowId, cancellationToken);
        if (existing is not null)
        {
            if (existing.Status != "Pending") return;
            existing.Attempt = attempt;
            existing.RequestedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            _db.Approvals.Add(new WorkflowApprovalEntity { Id = Guid.NewGuid(), WorkflowId = workflowId, Attempt = attempt, Status = "Pending", RequestedAt = DateTimeOffset.UtcNow });
        }
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<ApprovalRecordDto?> GetApprovalAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var entity = await _db.Approvals.AsNoTracking().SingleOrDefaultAsync(x => x.WorkflowId == workflowId, cancellationToken);
        return entity is null ? null : ToDto(entity);
    }

    public async Task<ApprovalDecisionResult> DecideApprovalAsync(Guid workflowId, bool approve, string decidedBy, string? reason, IPublishEndpoint publishEndpoint, CancellationToken cancellationToken)
    {
        var entity = await _db.Approvals.SingleOrDefaultAsync(x => x.WorkflowId == workflowId, cancellationToken);
        if (entity is null) return new ApprovalDecisionResult(ApprovalDecisionOutcome.NotRequested, null);
        if (entity.Status != "Pending") return new ApprovalDecisionResult(ApprovalDecisionOutcome.AlreadyDecided, ToDto(entity));

        entity.Status = approve ? "Approved" : "Rejected";
        entity.DecidedBy = decidedBy;
        entity.Reason = reason;
        entity.DecidedAt = DateTimeOffset.UtcNow;
        var attempt = entity.Attempt;
        if (approve)
            await publishEndpoint.Publish(new ApprovalGranted(workflowId, attempt, decidedBy, reason), cancellationToken);
        else
            await publishEndpoint.Publish(new ApprovalRejected(workflowId, attempt, decidedBy, reason), cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return new ApprovalDecisionResult(ApprovalDecisionOutcome.Decided, ToDto(entity));
    }

    public async Task<IReadOnlyList<WorkflowSummaryDto>> ListWorkflowsAsync(CancellationToken cancellationToken)
    {
        var workflows = await _db.Workflows.AsNoTracking().ToListAsync(cancellationToken);
        var latestAudit = await _db.AuditEntries.AsNoTracking()
            .GroupBy(x => x.WorkflowId)
            .Select(x => new { WorkflowId = x.Key, UpdatedAt = x.Max(a => a.CreatedAt) })
            .ToDictionaryAsync(x => x.WorkflowId, x => x.UpdatedAt, cancellationToken);
        return workflows.Select(x => new WorkflowSummaryDto(x.CorrelationId, x.CurrentState, x.Attempt, x.FailureReason,
            latestAudit.TryGetValue(x.CorrelationId, out var updatedAt) ? updatedAt : DateTimeOffset.UtcNow)).ToArray();
    }

    private static ApprovalRecordDto ToDto(WorkflowApprovalEntity entity)
        => new(entity.WorkflowId, entity.Attempt, entity.Status, entity.RequestedAt, entity.DecidedBy, entity.Reason, entity.DecidedAt);
}

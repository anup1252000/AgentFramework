using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Workflow;
using Microsoft.EntityFrameworkCore;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class PostgresStageQueue : IStageQueue
{
    private const int MaxDeliveries = 5;
    private readonly EngineeringDbContext _db;

    public PostgresStageQueue(EngineeringDbContext db) => _db = db;

    public async ValueTask EnqueueAsync(WorkflowStageMessage message, CancellationToken cancellationToken)
    {
        await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WorkflowStageJobs" ("Id", "WorkflowId", "Stage", "Attempt", "Payload", "Status", "DeliveryCount", "AvailableAt", "CreatedAt")
            VALUES ({Guid.NewGuid()}, {message.CorrelationId}, {message.Stage}, {message.Attempt}, {message.Payload}, 'Pending', 0, {DateTimeOffset.UtcNow}, {DateTimeOffset.UtcNow})
            ON CONFLICT ("WorkflowId", "Stage", "Attempt") DO NOTHING
            """, cancellationToken);
    }

    public async ValueTask<WorkflowStageMessage?> DequeueAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var jobs = await _db.StageJobs.FromSqlRaw("""
            SELECT * FROM "WorkflowStageJobs"
            WHERE ("Status" = 'Pending' AND "AvailableAt" <= NOW())
               OR ("Status" = 'Processing' AND "LeaseUntil" <= NOW())
            ORDER BY "CreatedAt"
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        var job = jobs.FirstOrDefault();
        if (job is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        job.Status = "Processing";
        job.DeliveryCount++;
        job.LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(2);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new WorkflowStageMessage(job.Id, job.WorkflowId, job.Attempt, job.Stage, job.Payload, job.DeliveryCount);
    }

    public async ValueTask RenewLeaseAsync(WorkflowStageMessage message, CancellationToken cancellationToken)
    {
        var updated = await _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "WorkflowStageJobs"
            SET "LeaseUntil" = {DateTimeOffset.UtcNow.AddMinutes(2)}
            WHERE "Id" = {message.JobId} AND "Status" = 'Processing'
            """, cancellationToken);
        if (updated != 1) throw new InvalidOperationException($"Stage job {message.JobId} no longer owns a processing lease.");
    }

    public async ValueTask CompleteAsync(WorkflowStageMessage message, CancellationToken cancellationToken)
    {
        var job = await _db.StageJobs.SingleOrDefaultAsync(x => x.Id == message.JobId, cancellationToken);
        if (job is null || job.Status == "Completed") return;
        job.Status = "Completed";
        job.LeaseUntil = null;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async ValueTask<bool> FailAsync(WorkflowStageMessage message, string error, CancellationToken cancellationToken)
    {
        var job = await _db.StageJobs.SingleOrDefaultAsync(x => x.Id == message.JobId, cancellationToken);
        if (job is null) throw new InvalidOperationException($"Stage job {message.JobId} disappeared while being processed.");
        job.LastError = error.Length > 4000 ? error[..4000] : error;
        job.LeaseUntil = null;
        if (job.DeliveryCount >= MaxDeliveries)
        {
            job.Status = "Failed";
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }

        job.Status = "Pending";
        job.AvailableAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(60, Math.Pow(2, job.DeliveryCount)));
        await _db.SaveChangesAsync(cancellationToken);
        return false;
    }
}

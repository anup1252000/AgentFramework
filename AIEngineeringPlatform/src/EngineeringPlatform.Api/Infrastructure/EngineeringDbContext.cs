using EngineeringPlatform.Api.Workflow;
using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class EngineeringDbContext : DbContext
{
    public EngineeringDbContext(DbContextOptions<EngineeringDbContext> options) : base(options) { }

    public DbSet<EngineeringWorkflowState> Workflows => Set<EngineeringWorkflowState>();
    public DbSet<WorkflowDocumentEntity> Documents => Set<WorkflowDocumentEntity>();
    public DbSet<WorkflowArtifactEntity> Artifacts => Set<WorkflowArtifactEntity>();
    public DbSet<WorkflowAuditEntity> AuditEntries => Set<WorkflowAuditEntity>();
    public DbSet<WorkflowStageJobEntity> StageJobs => Set<WorkflowStageJobEntity>();
    public DbSet<WorkflowApprovalEntity> Approvals => Set<WorkflowApprovalEntity>();
    public DbSet<InboxState> Inboxes => Set<InboxState>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<OutboxState> Outboxes => Set<OutboxState>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddInboxStateEntity();
        modelBuilder.AddOutboxMessageEntity();
        modelBuilder.AddOutboxStateEntity();

        modelBuilder.Entity<EngineeringWorkflowState>(entity =>
        {
            entity.ToTable("Workflows");
            entity.HasKey(x => x.CorrelationId);
            entity.Property(x => x.CurrentState).IsRequired();
        });
        modelBuilder.Entity<WorkflowDocumentEntity>(entity =>
        {
            entity.ToTable("WorkflowDocuments");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.WorkflowId).IsUnique();
            entity.HasIndex(x => x.IdempotencyKey).IsUnique();
            entity.Property(x => x.FileName).HasMaxLength(255).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.IdempotencyKey).HasMaxLength(128);
        });
        modelBuilder.Entity<WorkflowArtifactEntity>(entity =>
        {
            entity.ToTable("WorkflowArtifacts");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.WorkflowId, x.Type, x.Name });
        });
        modelBuilder.Entity<WorkflowAuditEntity>(entity =>
        {
            entity.ToTable("WorkflowAuditEntries");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.WorkflowId);
        });
        modelBuilder.Entity<WorkflowStageJobEntity>(entity =>
        {
            entity.ToTable("WorkflowStageJobs");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.WorkflowId, x.Stage, x.Attempt }).IsUnique();
            entity.HasIndex(x => new { x.Status, x.AvailableAt, x.CreatedAt });
            entity.Property(x => x.Stage).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(32).IsRequired();
        });
        modelBuilder.Entity<WorkflowApprovalEntity>(entity =>
        {
            entity.ToTable("WorkflowApprovals");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.WorkflowId).IsUnique();
            entity.Property(x => x.Status).HasMaxLength(32).IsRequired();
            entity.Property(x => x.DecidedBy).HasMaxLength(256);
        });
    }
}

public sealed class WorkflowDocumentEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public byte[] Content { get; set; } = [];
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class WorkflowArtifactEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public string Content { get; set; } = "";
    public bool Simulated { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class WorkflowAuditEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public string Action { get; set; } = "";
    public string Details { get; set; } = "";
    public bool Simulated { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class WorkflowApprovalEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public int Attempt { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTimeOffset RequestedAt { get; set; }
    public string? DecidedBy { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
}

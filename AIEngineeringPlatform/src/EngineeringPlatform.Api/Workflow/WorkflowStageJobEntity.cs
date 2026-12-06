namespace EngineeringPlatform.Api.Workflow;

public sealed class WorkflowStageJobEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public string Stage { get; set; } = "";
    public int Attempt { get; set; }
    public string Payload { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public int DeliveryCount { get; set; }
    public DateTimeOffset AvailableAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

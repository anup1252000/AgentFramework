using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace EngineeringPlatform.Api.Application;

public static class PlatformTelemetry
{
    public const string SourceName = "EngineeringPlatform";
    public static ActivitySource Activities { get; } = new(SourceName);
    public static Meter Metrics { get; } = new(SourceName);
    public static Counter<long> WorkflowSubmissions { get; } = Metrics.CreateCounter<long>("engineering.workflow.submissions");
    public static Counter<long> StageExecutions { get; } = Metrics.CreateCounter<long>("engineering.workflow.stage.executions");

    public static void RecordSubmission(string mode, bool duplicate)
        => WorkflowSubmissions.Add(1,
            new KeyValuePair<string, object?>("mode", mode),
            new KeyValuePair<string, object?>("duplicate", duplicate));

    public static void RecordStage(string stage, string outcome, bool simulated)
        => StageExecutions.Add(1,
            new KeyValuePair<string, object?>("stage", stage),
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("simulated", simulated));
}

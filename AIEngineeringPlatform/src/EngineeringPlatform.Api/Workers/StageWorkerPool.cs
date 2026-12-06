using System.Diagnostics;
using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Infrastructure;
using EngineeringPlatform.Api.Workflow;
using MassTransit;

namespace EngineeringPlatform.Api.Workers;

public sealed class StageWorkerPool : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IBus _bus;
    private readonly ILogger<StageWorkerPool> _logger;
    private readonly bool _mock;

    public StageWorkerPool(IServiceScopeFactory scopeFactory, IBus bus, ILogger<StageWorkerPool> logger, IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _bus = bus;
        _logger = logger;
        _mock = !string.Equals(configuration["Engineering:Profile"], "external", StringComparison.OrdinalIgnoreCase);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var queue = scope.ServiceProvider.GetRequiredService<IStageQueue>();
            var item = await queue.DequeueAsync(stoppingToken);
            if (item is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
                continue;
            }

            var store = scope.ServiceProvider.GetRequiredService<IWorkflowStore>();
            using var activity = PlatformTelemetry.Activities.StartActivity("workflow.stage.execute");
            activity?.SetTag("workflow.id", item.CorrelationId);
            activity?.SetTag("workflow.stage", item.Stage);
            activity?.SetTag("workflow.attempt", item.Attempt);
            using var stageCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            using var leaseCancellation = new CancellationTokenSource();
            var leaseRenewal = _mock ? Task.CompletedTask : RenewLeaseAsync(item, stageCancellation, leaseCancellation.Token);

            try
            {
                await store.AuditAsync(item.CorrelationId, "stage-started", item.Stage, _mock, stoppingToken);
                if (store is InMemoryWorkflowStore statusStore)
                {
                    var state = item.Stage switch
                    {
                        "analyst" => "Analysing", "architect" => "Architecting", "agile" => "Planning",
                        "work-items" => "CreatingWorkItems", "developer" => "Developing",
                        "review" => "Reviewing", "test" => "Testing", "report" => "Reporting", _ => "Failed"
                    };
                    statusStore.SetStatus(item.CorrelationId, state, item.Attempt, 0, 0, null);
                }

                if (!_mock)
                {
                    var executor = scope.ServiceProvider.GetRequiredService<IExternalStageExecutor>();
                    await executor.ExecuteAsync(item, stageCancellation.Token);
                    await store.AuditAsync(item.CorrelationId, "stage-completed", item.Stage, false, stoppingToken);
                    await queue.CompleteAsync(item, stoppingToken);
                    PlatformTelemetry.RecordStage(item.Stage, "completed", false);
                    continue;
                }

                switch (item.Stage)
                {
                    case "analyst":
                        await store.SaveArtifactAsync(item.CorrelationId, "analysis", "analyst-result", "Mock analyst result: requirements extraction simulated", true, stoppingToken);
                        await _bus.Publish(new AnalystCompleted(item.CorrelationId, item.Attempt), stoppingToken);
                        break;
                    case "architect":
                        await store.SaveArtifactAsync(item.CorrelationId, "architecture", "architecture-result", "Mock architecture result: service impact simulated", true, stoppingToken);
                        await _bus.Publish(new ArchitectCompleted(item.CorrelationId, item.Attempt), stoppingToken);
                        break;
                    case "agile":
                        await store.SaveArtifactAsync(item.CorrelationId, "backlog", "backlog-result", "Mock backlog result: work items simulated", true, stoppingToken);
                        await _bus.Publish(new BacklogCompleted(item.CorrelationId, item.Attempt), stoppingToken);
                        break;
                    case "work-items":
                        await store.SaveArtifactAsync(item.CorrelationId, "work-item", "work-items", "Mock work items simulated", true, stoppingToken);
                        await _bus.Publish(new WorkItemsCreated(item.CorrelationId, item.Attempt), stoppingToken);
                        break;
                    case "developer":
                        await store.SaveArtifactAsync(item.CorrelationId, "artifact", "developer-change", "No repository changes; deterministic developer simulation", true, stoppingToken);
                        await _bus.Publish(new DevelopmentCompleted(item.CorrelationId, item.Attempt), stoppingToken);
                        break;
                    case "review":
                        await store.SaveArtifactAsync(item.CorrelationId, "review", "code-review", "No source diff was reviewed; simulated outcome", true, stoppingToken);
                        await _bus.Publish(new CodeReviewPassed(item.CorrelationId, item.Attempt), stoppingToken);
                        break;
                    case "test":
                        await store.SaveArtifactAsync(item.CorrelationId, "test", "test-result", "No build or tests were executed; simulated outcome", true, stoppingToken);
                        await _bus.Publish(new TestsPassed(item.CorrelationId, item.Attempt), stoppingToken);
                        break;
                    case "report":
                        var report = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            workflowId = item.CorrelationId,
                            status = "completed",
                            simulated = true,
                            evidenceStatus = "Simulated",
                            limitations = new[] { "No repository changes, code review, or actual tests were performed." }
                        });
                        await store.SaveArtifactAsync(item.CorrelationId, "report", "delivery-report", report, true, stoppingToken);
                        await _bus.Publish(new WorkflowCompleted(item.CorrelationId, item.Attempt), stoppingToken);
                        if (store is InMemoryWorkflowStore mockStore)
                            mockStore.SetStatus(item.CorrelationId, "Completed", item.Attempt, 0, 0, null);
                        break;
                    default:
                        throw new InvalidOperationException($"Unsupported workflow stage '{item.Stage}'.");
                }

                await store.AuditAsync(item.CorrelationId, "stage-completed", item.Stage, true, stoppingToken);
                await queue.CompleteAsync(item, stoppingToken);
                PlatformTelemetry.RecordStage(item.Stage, "completed", true);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
                _logger.LogError(exception, "Stage {Stage} failed for workflow {WorkflowId}", item.Stage, item.CorrelationId);
                await store.AuditAsync(item.CorrelationId, "stage-failed", $"{item.Stage}: {exception.Message}", _mock, stoppingToken);
                var terminal = await queue.FailAsync(item, exception.Message, stoppingToken);
                PlatformTelemetry.RecordStage(item.Stage, terminal ? "failed" : "retrying", _mock);
                if (terminal)
                {
                    await _bus.Publish(new WorkflowFailed(item.CorrelationId, item.Attempt, $"Stage {item.Stage} failed after bounded delivery retries."), stoppingToken);
                    if (store is InMemoryWorkflowStore failedStore)
                        failedStore.SetStatus(item.CorrelationId, "Failed", item.Attempt, 0, 0, exception.Message);
                }
            }
            finally
            {
                leaseCancellation.Cancel();
                await leaseRenewal;
            }
        }
    }

    private async Task RenewLeaseAsync(WorkflowStageMessage item, CancellationTokenSource stageCancellation, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                await using var renewalScope = _scopeFactory.CreateAsyncScope();
                var queue = renewalScope.ServiceProvider.GetRequiredService<IStageQueue>();
                await queue.RenewLeaseAsync(item, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not renew lease for stage {Stage} of workflow {WorkflowId}; cancelling execution", item.Stage, item.CorrelationId);
            stageCancellation.Cancel();
        }
    }
}

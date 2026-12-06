using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Workflow;
using MassTransit;

namespace EngineeringPlatform.Api.Workers;

public sealed class StageCommandConsumer :
    IConsumer<StartAnalystCommand>, IConsumer<RunArchitectCommand>, IConsumer<RunAgileMasterCommand>,
    IConsumer<CreateWorkItemsCommand>, IConsumer<RunDeveloperCommand>, IConsumer<RunCodeReviewCommand>,
    IConsumer<RunTestArchitectCommand>, IConsumer<GenerateDeliveryReportCommand>
{
    private readonly IStageQueue _queue;
    public StageCommandConsumer(IStageQueue queue) => _queue = queue;

    public Task Consume(ConsumeContext<StartAnalystCommand> context) => Enqueue(context, "analyst", context.Message.CorrelationId, context.Message.Attempt);
    public Task Consume(ConsumeContext<RunArchitectCommand> context) => Enqueue(context, "architect", context.Message.CorrelationId, context.Message.Attempt);
    public Task Consume(ConsumeContext<RunAgileMasterCommand> context) => Enqueue(context, "agile", context.Message.CorrelationId, context.Message.Attempt);
    public Task Consume(ConsumeContext<CreateWorkItemsCommand> context) => Enqueue(context, "work-items", context.Message.CorrelationId, context.Message.Attempt);
    public async Task Consume(ConsumeContext<RunDeveloperCommand> context)
        => await _queue.EnqueueAsync(new WorkflowStageMessage(Guid.Empty, context.Message.CorrelationId, context.Message.Attempt, "developer", context.Message.ReworkReason ?? ""), context.CancellationToken);
    public Task Consume(ConsumeContext<RunCodeReviewCommand> context) => Enqueue(context, "review", context.Message.CorrelationId, context.Message.Attempt);
    public Task Consume(ConsumeContext<RunTestArchitectCommand> context) => Enqueue(context, "test", context.Message.CorrelationId, context.Message.Attempt);
    public Task Consume(ConsumeContext<GenerateDeliveryReportCommand> context) => Enqueue(context, "report", context.Message.CorrelationId, context.Message.Attempt);

    private async Task Enqueue<T>(ConsumeContext<T> context, string stage, Guid id, int attempt) where T : class
        => await _queue.EnqueueAsync(new WorkflowStageMessage(Guid.Empty, id, attempt, stage, ""), context.CancellationToken);
}

using System.Collections.Concurrent;
using System.Threading.Channels;
using EngineeringPlatform.Api.Application;

namespace EngineeringPlatform.Api.Workers;

public sealed class StageQueue : IStageQueue
{
    private const int MaxDeliveries = 5;
    private readonly Channel<WorkflowStageMessage> _channel = Channel.CreateBounded<WorkflowStageMessage>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.Wait });
    private readonly ConcurrentDictionary<(Guid WorkflowId, string Stage, int Attempt), byte> _knownJobs = new();

    public async ValueTask EnqueueAsync(WorkflowStageMessage message, CancellationToken cancellationToken)
    {
        var key = (message.CorrelationId, message.Stage, message.Attempt);
        if (_knownJobs.TryAdd(key, 0))
        {
            try
            {
                await _channel.Writer.WriteAsync(message with { JobId = message.JobId == Guid.Empty ? Guid.NewGuid() : message.JobId }, cancellationToken);
            }
            catch
            {
                _knownJobs.TryRemove(key, out _);
                throw;
            }
        }
    }

    public async ValueTask<WorkflowStageMessage?> DequeueAsync(CancellationToken cancellationToken)
        => await _channel.Reader.ReadAsync(cancellationToken);

    public ValueTask RenewLeaseAsync(WorkflowStageMessage message, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask CompleteAsync(WorkflowStageMessage message, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public async ValueTask<bool> FailAsync(WorkflowStageMessage message, string error, CancellationToken cancellationToken)
    {
        if (message.DeliveryCount + 1 >= MaxDeliveries) return true;
        await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, message.DeliveryCount + 1))), cancellationToken);
        await _channel.Writer.WriteAsync(message with { DeliveryCount = message.DeliveryCount + 1 }, cancellationToken);
        return false;
    }
}

namespace Sia;

public sealed class SchedulerTickMessage(Scheduler scheduler, ScheduleLabel? label = null)
    : IWorldMessage
{
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Scheduler Scheduler { get; } = scheduler;
    public ScheduleLabel? Label { get; } = label;
    public Task Completion => _completion.Task;

    void IWorldMessage.Reject(Exception error) => _completion.TrySetException(error);

    public void Execute(in WorldContext context)
    {
        try {
            if (!ReferenceEquals(Scheduler.World, context.World)) {
                throw new ArgumentException("The scheduler belongs to a different world.", nameof(context));
            }
            if (Label is { } label) {
                Scheduler.TickSchedule(label, context.Cancellation);
            }
            else {
                Scheduler.Tick(context.Cancellation);
            }
            _completion.TrySetResult();
        }
        catch (Exception error) {
            _completion.TrySetException(error);
            throw;
        }
    }
}

namespace Sia;

public interface IWorldMessage
{
    public void Execute(in WorldContext context);

    public void Reject(Exception error) { }
}

public interface IAsyncWorldMessage : IWorldMessage
{
    public Task ExecuteAsync(in WorldContext context);
}

public interface IBlockingWorldMessage : IWorldMessage
{
    public void ExecuteBlocking(in WorldContext context);
}

public readonly record struct CommandMessage(CommandRequest Request) : IWorldMessage
{
    public readonly void Execute(in WorldContext context)
        => Request.Executor(context.World, Request.Target, Request.Command);
}

public readonly record struct EventMessage<TEvent>(Entity Target, TEvent Event)
    : IWorldMessage
    where TEvent : IEvent
{
    public readonly void Execute(in WorldContext context)
        => context.World.Send(Target, Event);
}

public sealed class TickMessage(SystemStage stage) : IWorldMessage
{
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SystemStage Stage { get; } = stage;
    public Task Completion => _completion.Task;

    void IWorldMessage.Reject(Exception error) => _completion.TrySetException(error);

    public void Execute(in WorldContext context)
    {
        try {
            if (!ReferenceEquals(Stage.World, context.World)) {
                throw new ArgumentException("The stage was created for a different world.", nameof(context));
            }
            Stage.Tick(context.Cancellation);
            _completion.TrySetResult();
        }
        catch (Exception error) {
            _completion.TrySetException(error);
            throw;
        }
    }
}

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

public sealed class CompleteMessage : IWorldMessage
{
    public static CompleteMessage Instance { get; } = new();

    private CompleteMessage() {}

    public void Execute(in WorldContext context) {}
}

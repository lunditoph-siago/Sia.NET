namespace Sia;

public interface IWorldMessage
{
    void Execute(in WorldContext context);

    /// <summary>Called on behalf of the owning world when an earlier message failed and this accepted
    /// message will not execute. The actor records its failure before calling Reject. The callback may
    /// access the world. Waiting for this actor or an enclosing actor that is blocked on it is rejected.</summary>
    void Reject(Exception error) { }
}

public interface IAsyncWorldMessage : IWorldMessage
{
    Task ExecuteAsync(in WorldContext context);
}

public interface IBlockingWorldMessage : IWorldMessage
{
    void ExecuteBlocking(in WorldContext context);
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

public sealed class CompleteMessage : IWorldMessage
{
    public static CompleteMessage Instance { get; } = new();

    private CompleteMessage() {}

    public void Execute(in WorldContext context) {}
}

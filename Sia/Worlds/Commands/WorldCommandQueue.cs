using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Sia;

public readonly record struct CommandRequest
{
    public Entity Target { get; init; }

    public required ICommand Command {
        get;
        init {
            field = value;
            Executor = Execute<ICommand>;
        }
    }

    public Action<World, Entity, ICommand> Executor { get; init; }

    [SetsRequiredMembers]
    public CommandRequest(Entity Target, ICommand Command)
        => this = Create<ICommand>(Target, Command);

    public static CommandRequest Create<TCommand>(Entity target, in TCommand command)
        where TCommand : ICommand
        => new() {
            Target = target,
            Command = command,
            Executor = Execute<TCommand>
        };

    public static void Execute<TCommand>(World world, Entity target, ICommand command)
        where TCommand : ICommand
        => world.Execute<TCommand>(target, (TCommand)command);
}

public interface IWorldCommandQueue
{
    int Count { get; }

    void Enqueue(in CommandRequest request);
    int Apply(World world);
}

public sealed class WorldCommandQueue : IWorldCommandQueue
{
    private readonly ConcurrentQueue<CommandRequest> _requests = new();
    private readonly World? _owner;

    public WorldCommandQueue() {}

    internal WorldCommandQueue(World owner) => _owner = owner;

    public int Count => _requests.Count;
    internal bool IsEmpty => _requests.IsEmpty;

    public void Enqueue(in CommandRequest request)
        => _requests.Enqueue(request);

    public int Apply(World world)
    {
        if (IsEmpty) return 0;
        if (_owner != null && _owner != world) {
            throw new ArgumentException("The command queue belongs to another world.", nameof(world));
        }
        world.EnsureOwnerThread();
        using var tick = new World.Tick(world);
        return Drain(world);
    }

    internal int Drain(World world)
    {
        ObjectDisposedException.ThrowIf(world.IsDisposed && !IsEmpty, world);
        var count = 0;
        while (!world.IsDisposed && _requests.TryDequeue(out var request)) {
            request.Executor(world, request.Target, request.Command);
            count++;
        }
        return count;
    }
}

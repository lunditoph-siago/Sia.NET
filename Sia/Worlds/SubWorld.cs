using System.Runtime.CompilerServices;

namespace Sia;

public sealed class SubWorldContext(World parent) : IAddon, IWorldSource
{
    public World Parent { get; } = parent;
    public World Source => Parent;
}

public sealed class SubWorld : IDisposable
{
    public static TimeSpan DefaultActorDrainTimeout { get; } = TimeSpan.FromSeconds(5);

    public World Parent { get; }

    public World World { get; }

    public bool IsDisposed => World.IsDisposed;

    private readonly TimeSpan _actorDrainTimeout;

    public SubWorld(World parent, TimeSpan? actorDrainTimeout = null)
    {
        Parent = parent;
        World = new World();
        _actorDrainTimeout = actorDrainTimeout ?? DefaultActorDrainTimeout;

        World.AddAddon(() => new SubWorldContext(parent));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Tick(SystemStage stage, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (!ReferenceEquals(stage.World, World)) {
            throw new ArgumentException(
                "The stage was created for a different world.", nameof(stage));
        }

        stage.Tick(cancellation);
    }

    public void Dispose()
    {
        if (IsDisposed) { return; }

        if (World.Actor is { } actor) {
            actor.CompleteAndDispose(_actorDrainTimeout);
            return;
        }
        World.Dispose();
    }
}

public sealed class SubWorldAddon : IAddon, IDisposable
{
    private World? _parent;

    public SubWorld SubWorld { get; private set; } = null!;

    void IAddon.OnInitialize(World world)
    {
        if (Interlocked.CompareExchange(ref _parent, world, null) is not null) {
            throw new InvalidOperationException("The subworld already has a parent.");
        }
        try {
            SubWorld = new SubWorld(world);
        }
        catch {
            Volatile.Write(ref _parent, null);
            throw;
        }
    }

    void IAddon.OnUninitialize(World world)
    {
        Dispose();
        Volatile.Write(ref _parent, null);
    }

    public void Dispose()
    {
        using var cleanup = new WorldActor.DisposalScope(_parent?.Actor);
        SubWorld?.Dispose();
    }
}

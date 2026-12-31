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

    internal void PrepareDisposal()
    {
        if (World.IsDisposed) return;
        if (World.Actor is { IsCompleted: false } actor) {
            using var lifecycle = new World.LifecycleScope(Parent);
            World.CheckDisposal();
            actor.Drain(_actorDrainTimeout);
        }
        World.EnsureCanDisposeChild();
    }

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
        if (IsDisposed) {
            if (World.HasPendingDisposals) World.RetryDisposals();
            return;
        }

        if (World.Actor is { } actor) {
            if (!actor.IsCompleted) World.CheckDisposal();
            actor.CompleteAndDispose(_actorDrainTimeout);
            return;
        }
        World.Dispose();
    }
}

public sealed class SubWorldAddon : IAddon, IDisposable
{
    private sealed class Detach(SubWorldAddon addon, World child) : IWorldMessage
    {
        public void Execute(in WorldContext context) => Remove();

        public void Reject(Exception error) => Remove();

        private void Remove()
        {
            if (addon.SubWorld.World == child) addon._parent?.RemoveSubWorld(addon);
        }
    }

    private World? _parent;

    public SubWorld SubWorld { get; private set; } = null!;

    void IAddon.OnInitialize(World world)
    {
        if (Interlocked.CompareExchange(ref _parent, world, null) is not null) {
            throw new InvalidOperationException("The subworld already has a parent.");
        }
        try {
            if (SubWorld is { IsDisposed: false } or { World.HasPendingDisposals: true }) {
                throw new InvalidOperationException("The previous subworld has not finished shutting down.");
            }
            SubWorld = new SubWorld(world);
            SubWorld.World.OnDisposed += OnChildDisposed;
        }
        catch {
            Volatile.Write(ref _parent, null);
            throw;
        }
    }

    void IAddon.OnUninitialize(World world)
    {
        if (world != _parent) throw new InvalidOperationException("The subworld belongs to another parent.");
        SubWorld.World.OnDisposed -= OnChildDisposed;
        try {
            SubWorld.Dispose();
        }
        catch {
            if (!SubWorld.IsDisposed || SubWorld.World.HasPendingDisposals) world.DeferDisposal(SubWorld);
            throw;
        }
        finally {
            Volatile.Write(ref _parent, null);
        }
    }

    private void OnChildDisposed(World child)
    {
        if (_parent is not { } parent) return;
        if (parent.Actor is { IsOwnerThread: false } actor) {
            actor.PostCleanup(new Detach(this, child));
            return;
        }
        parent.RemoveSubWorld(this);
    }

    public void Dispose()
    {
        var child = SubWorld;
        if (child == null || (_parent == null && child.IsDisposed && !child.World.HasPendingDisposals)) return;
        if (child.Parent.Actor?.TryRunCleanup(this, static (in item) => item.Dispose()) == true) return;
        if (_parent is not { } parent || !parent.RemoveSubWorld(this)) child.Dispose();
    }
}

using System.Diagnostics.CodeAnalysis;

namespace Sia.Reactors;

public abstract class ReactorBase : IAddon
{
    protected delegate void ForeverListener<UEvent>(Entity target, in UEvent e)
        where UEvent : IEvent;

    private event Action? ListenerCleanup;
    private World? _registration;

    [AllowNull]
    public World World { get; private set; }

    void IAddon.OnInitialize(World world)
    {
        if (Interlocked.CompareExchange(ref _registration, world, null) != null) {
            throw new InvalidOperationException("The reactor is already attached.");
        }
        try {
            OnInitialize(world);
        }
        catch {
            Volatile.Write(ref _registration, null);
            throw;
        }
    }

    void IAddon.OnUninitialize(World world)
    {
        if (world != _registration) throw new InvalidOperationException("The reactor belongs to another world.");
        world.EnsureOwnerThread();
        try {
            OnUninitialize(world);
        }
        finally {
            Volatile.Write(ref _registration, null);
        }
    }

    protected void Listen(IEventListener<Entity> listener)
    {
        var dispatcher = World.Dispatcher;
        dispatcher.Listen(listener);
        ListenerCleanup += () => dispatcher.RetireListener(listener);
    }

    protected void Listen<UEvent>(WorldDispatcher.Listener<UEvent> listener)
        where UEvent : IEvent
    {
        var dispatcher = World.Dispatcher;
        dispatcher.Listen(listener);
        ListenerCleanup += () => dispatcher.RetireListener(listener);
    }

    protected void Listen<UEvent>(ForeverListener<UEvent> listener)
        where UEvent : IEvent
    {
        Listen<UEvent>((Entity entity, in UEvent e) => {
            listener(entity, e);
            return false;
        });
    }

    protected void Listen(Entity target, IEventListener<Entity> listener)
    {
        var dispatcher = World.Dispatcher;
        dispatcher.Listen(target, listener);
        ListenerCleanup += () => dispatcher.RetireListener(target, listener);
    }

    public virtual void OnInitialize(World world)
    {
        World = world;
    }

    public virtual void OnUninitialize(World world)
    {
        var cleanup = ListenerCleanup;
        ListenerCleanup = null;

        var outcome = Outcome<Exception>.Success;
        foreach (var unlisten in Delegate.EnumerateInvocationList(cleanup)) {
            outcome = outcome.Attempt(unlisten);
        }
        outcome.ThrowIfFailed();
    }
}

public abstract class ReactorBase<TTypeUnion> : ReactorBase
    where TTypeUnion : ITypeUnion, new()
{
    private QuerySubscription? _subscription;

    [AllowNull]
    protected IReactiveEntityQuery Query { get; private set; }

    protected abstract QuerySubscription Subscribe(IReactiveEntityQuery query);

    public override void OnInitialize(World world)
    {
        base.OnInitialize(world);
        try {
            Query = world.Query<TTypeUnion>();
            _subscription = Subscribe(Query);
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt((owner: this, world), static (in item) => item.owner.OnUninitialize(item.world))
                .ThrowFailure();
        }
    }

    public override void OnUninitialize(World world)
    {
        var subscription = _subscription;
        _subscription = null;
        Query = null;
        var result = Outcome<Exception>.Success.Attempt(() => base.OnUninitialize(world));
        if (subscription is not null) {
            result = result.Attempt(subscription.Dispose);
        }
        result.ThrowIfFailed();
    }
}

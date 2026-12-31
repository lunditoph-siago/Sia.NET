using System.Diagnostics.CodeAnalysis;

namespace Sia.Reactors;

public abstract class ReactorBase : IAddon
{
    protected delegate void ForeverListener<UEvent>(Entity target, in UEvent e)
        where UEvent : IEvent;

    private event Action? ListenerCleanup;
    private enum Attachment { Manual, Claimed, Initializing, Registered, Detaching }
    private Attachment _attachment;
    private World? _registration;

    [AllowNull]
    public World World { get; private set; }

    public bool IsAttachedTo(World world) => _registration == world;

    private void Claim(World world)
    {
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        if (Interlocked.CompareExchange(ref _registration, world, null) != null) {
            throw new InvalidOperationException("The reactor is already attached.");
        }
    }

    void IAddon.OnInitialize(World world)
    {
        Claim(world);
        _attachment = Attachment.Claimed;
        try {
            OnInitialize(world);
            _attachment = Attachment.Registered;
        }
        catch (Exception error) {
            var result = RetireListeners(Outcome<Exception>.Failure(error));
            Volatile.Write(ref _registration, null);
            result.ThrowFailure();
        }
    }

    void IAddon.OnUninitialize(World world)
    {
        if (!IsAttachedTo(world)) throw new InvalidOperationException("The reactor is not registered with this world.");
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        if (IsInitializing) throw new InvalidOperationException("The reactor is initializing.");
        if (_attachment == Attachment.Detaching) throw new InvalidOperationException("The reactor is detaching.");
        _attachment = Attachment.Detaching;
        try {
            OnUninitialize(world);
        }
        catch (Exception error) {
            RetireListeners(Outcome<Exception>.Failure(error)).ThrowFailure();
        }
        finally {
            Volatile.Write(ref _registration, null);
        }
    }

    internal virtual bool IsInitializing => _attachment is Attachment.Claimed or Attachment.Initializing;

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
        if (IsAttachedTo(world) && _attachment == Attachment.Claimed) {
            _attachment = Attachment.Initializing;
        }
        else {
            Claim(world);
            _attachment = Attachment.Manual;
        }
        World = world;
    }

    public virtual void OnUninitialize(World world)
    {
        if (!IsAttachedTo(world)) throw new InvalidOperationException("The reactor is not registered with this world.");
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        var result = RetireListeners(Outcome<Exception>.Success);
        if (_attachment == Attachment.Manual) Volatile.Write(ref _registration, null);
        result.ThrowIfFailed();
    }

    private Outcome<Exception> RetireListeners(Outcome<Exception> outcome)
    {
        var cleanup = ListenerCleanup;
        ListenerCleanup = null;

        foreach (var unlisten in Delegate.EnumerateInvocationList(cleanup)) {
            outcome = outcome.Attempt(unlisten);
        }
        return outcome;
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
        if (!IsAttachedTo(world)) throw new InvalidOperationException("The reactor is not registered with this world.");
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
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

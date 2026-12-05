using System.Runtime.CompilerServices;

namespace Sia;

public sealed class WorldDispatcher : Dispatcher<IEvent>
{
    private sealed class EntityListeners : ListenerList
    {
        private readonly WeakReference<EntityState> _state = new(null!);
        private ulong _token;

        public Entity Target {
            get => _state.TryGetTarget(out var state) && state.Token == _token ? new(state) : default;
            set {
                var state = value.IsValid ? value.GetStateUnchecked() : null;
                _token = state?.Token ?? 0;
                _state.SetTarget(state!);
            }
        }
    }

    public World World { get; }
    private ConditionalWeakTable<EntityState, StrongBox<ulong>>? _eventSinks;

    internal WorldDispatcher(World world)
    {
        World = world;
    }

    private protected override ListenerList BindTarget(ListenerList? listeners, Entity target)
    {
        var bound = (EntityListeners?)listeners ?? new() { Targeted = true };
        bound.Target = target;
        return bound;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Send<UEvent>(Entity target, in UEvent e)
        => Send(target, e, owned: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Send<UEvent>(Entity target, in UEvent e, bool owned) where UEvent : IEvent
    {
        World.EnsureOwnerThread();
        var state = target.IsValid ? target.GetStateUnchecked() : null;
        var owner = state?.EventSink;
        if (!owned) {
            if (owner != null && !ReferenceEquals(state!.Host!.World, World)) {
                throw new ArgumentException("The entity belongs to a different world.", nameof(target));
            }
            if (owner is null && HasNoListeners<UEvent>()) return;
        }
        SendToListeners(target, e, owner as IEventSink<Entity, UEvent>);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void SendAddAndSet<TComponent>(Entity target)
    {
        if (!target.IsValid) return;
        var add = WorldEvents.Add<TComponent>.Instance;
        World.EnsureOwnerThread();
        var state = target.IsValid ? target.GetStateUnchecked() : null;
        var owner = state?.EventSink;
        if (owner != null && !ReferenceEquals(state!.Host!.World, World)) {
            throw new ArgumentException("The entity belongs to a different world.", nameof(target));
        }
        if (owner is null && HasNoListeners<WorldEvents.Add<TComponent>>()) {
            var set = WorldEvents.Set<TComponent>.Instance;
            World.EnsureOwnerThread();
            state = target.IsValid ? target.GetStateUnchecked() : null;
            if (state?.EventSink is null && HasNoListeners<WorldEvents.Set<TComponent>>()) return;
            Send(target, set);
            return;
        }
        SendToListeners(target, add, owner as IEventSink<Entity, WorldEvents.Add<TComponent>>);
        if (target.IsValid) {
            Send(target, WorldEvents.Set<TComponent>.Instance);
        }
    }

    public void AttachEventSink(Entity target, IEventSink<Entity> owner)
    {
        World.EnsureOwnerThread();
        ArgumentNullException.ThrowIfNull(owner);
        var state = target.GetState();
        if (!ReferenceEquals(state.Host!.World, World)) {
            throw new ArgumentException("Foreign entity.", nameof(target));
        }
        if (state.EventSink != null) {
            throw new InvalidOperationException("Entity already has an event owner.");
        }
        (_eventSinks ??= new()).GetOrCreateValue(state).Value = state.Token;
        state.EventSink = owner;
    }

    public override void UnlistenAll(Entity target)
    {
        if (!World.IsDisposed && World.Actor is not { IsCompleted: true }) {
            World.EnsureOwnerThread();
        }
        DetachEntityListeners(target);
    }

    internal void DetachEntityListeners(Entity target)
    {
        if (IsSending || !HasNoUntypedListeners) base.UnlistenAll(target);
        if (target.GetStateUnchecked() is { EventSink: not null } state && target.References(state)
            && _eventSinks is { } sinks && sinks.Remove(state, out var token) && token.Value == state.Token) {
            state.EventSink = null;
        }
    }

    internal void DetachHostListeners(IEntityHost host)
    {
        var targets = TargetListeners;
        if (targets is null && _eventSinks is null) return;
        if (host is IWorldBatchHost { IsExactArrayHost: true }) {
            var count = host.Count;
            if (count == 0 || count <= targets?.Count) {
                for (var i = 0; i < count; i++) DetachEntityListeners(host.GetEntity(i));
                return;
            }
        }
        if (targets != null) {
            foreach (EntityListeners listeners in targets) {
                var entity = listeners.Target;
                if (ReferenceEquals(entity.Host, host)) DetachEntityListeners(entity);
            }
        }
        if (_eventSinks is { } sinks) {
            foreach (var (state, token) in sinks) {
                if (ReferenceEquals(state.Host, host) && state.Token == token.Value) {
                    state.EventSink = null;
                    sinks.Remove(state);
                }
            }
        }
    }

    public override void Clear()
    {
        World.EnsureOwnerThread();
        base.Clear();
        if (_eventSinks is { } sinks) {
            foreach (var (state, token) in sinks) {
                if (state.Token == token.Value) state.EventSink = null;
            }
            _eventSinks = null;
        }
    }
}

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
    private List<Dictionary<Entity, bool>>? _closingTargets;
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
        if (_eventSinks is { } sinks && target.GetStateUnchecked() is { } state
            && (state.EventSink != null ? target.References(state) : !target.IsValid)
            && sinks.Remove(state, out var token) && token.Value == state.Token) {
            state.EventSink = null;
        }
    }

    internal void DetachHostListeners<TEntity, TInnerHost>(WorldEntityHost<TEntity, TInnerHost> host, out Dictionary<Entity, bool>? candidates)
        where TEntity : struct, IHList
        where TInnerHost : IEntityHost<TEntity>, new()
    {
        candidates = null;
        var targets = TargetListeners;
        if (targets is null && _eventSinks is null) return;
        var storage = host.InnerHost.GetType();
        if (storage == typeof(ArrayEntityHost<TEntity>) || storage == typeof(UnmanagedArrayEntityHost<TEntity>)) {
            var count = host.Count;
            if (targets != null && _eventSinks is null && targets.Count < count) {
                foreach (EntityListeners listeners in targets) {
                    var entity = listeners.Target;
                    if (ReferenceEquals(entity.Host, host) && entity.Slot >= 0) DetachEntityListeners(entity);
                }
            }
            else {
                for (var i = 0; i < count; i++) DetachEntityListeners(host.GetEntity(i));
            }
            return;
        }
        var pending = SnapshotHostListenerTargets(host);
        if (pending is null) return;
        (_closingTargets ??= []).Add(pending);
        candidates = pending;
        var result = Outcome<Exception>.Success;
        foreach (var (entity, _) in candidates) {
            try {
                if (IsHostMember(host, entity)) candidates[entity] = true;
            }
            catch (Exception error) {
                result = result.Combine(Outcome<Exception>.Failure(error));
            }
        }
        result.ThrowIfFailed();
    }

    internal void DetachClosingTarget(EntityState state)
    {
        if (_closingTargets is not { Count: > 0 } scopes) return;
        var entity = new Entity(state);
        foreach (var targets in scopes) {
            if (targets.Remove(entity)) {
                RetireTargetListeners(entity);
                if (_eventSinks?.Remove(state) == true) state.EventSink = null;
            }
        }
    }

    internal void EndHostListenerCleanup()
    {
        var scopes = _closingTargets!;
        var targets = scopes[^1];
        scopes.RemoveAt(scopes.Count - 1);
        foreach (var (entity, _) in targets) {
            if (!entity.IsValid) continue;
            var pending = false;
            foreach (var outer in scopes) {
                if (outer.ContainsKey(entity)) {
                    pending = true;
                    break;
                }
            }
            entity.GetStateUnchecked().HasPendingListenerCleanup = pending;
        }
    }

    private Dictionary<Entity, bool>? SnapshotHostListenerTargets(IEntityHost host)
    {
        Dictionary<Entity, bool>? candidates = null;
        if (TargetListeners is { } targets) {
            foreach (EntityListeners listeners in targets) {
                var entity = listeners.Target;
                if (ReferenceEquals(entity.Host, host) && (candidates ??= []).TryAdd(entity, false)) {
                    entity.GetStateUnchecked().HasPendingListenerCleanup = true;
                }
            }
        }
        if (_eventSinks is { } sinks) {
            foreach (var (state, token) in sinks) {
                if (ReferenceEquals(state.Host, host) && state.Token == token.Value
                    && (candidates ??= []).TryAdd(new(state), false)) {
                    state.HasPendingListenerCleanup = true;
                }
            }
        }
        return candidates;
    }

    internal void DetachRemainingHostMember(IEntityHost host, Entity entity)
    {
        bool member;
        try {
            member = IsHostMember(host, entity);
        }
        catch (ObjectDisposedException) {
            member = ReferenceEquals(entity.Host, host) && entity.Slot >= 0;
        }
        if (member) DetachEntityListeners(entity);
    }

    private static bool IsHostMember(IEntityHost host, Entity entity)
    {
        for (var attempt = 0; attempt < 2; attempt++) {
            if (!ReferenceEquals(entity.Host, host) || entity.Slot < 0) return false;
            var versionBefore = host.Version;
            if (!ReferenceEquals(entity.Host, host)) return false;
            var slot = entity.Slot;
            if (slot < 0) return false;

            Entity current;
            try {
                current = host.GetEntity(slot);
            }
            catch (Exception error) when (error is ArgumentOutOfRangeException or IndexOutOfRangeException or KeyNotFoundException) {
                current = default;
            }
            if (!ReferenceEquals(entity.Host, host)) return false;
            var versionAfter = host.Version;
            if (!ReferenceEquals(entity.Host, host)) return false;
            if (versionAfter != versionBefore || entity.Slot != slot) continue;

            return current == entity;
        }
        throw new InvalidOperationException("The host changed while detaching entity listeners.");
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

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
    {
        ObjectDisposedException.ThrowIf(World.IsDisposed, World);
        Dispatch(target, e);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Dispatch<UEvent>(Entity target, in UEvent e) where UEvent : IEvent
    {
        var sink = GetEventSink<UEvent>(target, validateOwner: true);
        if (sink is not null || MayHaveListeners) SendToListeners(target, e, sink);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Publish<TCommand>(Entity target, in TCommand command) where TCommand : ICommand
    {
        if (World.IsDisposed) return;
        if (!World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        IEventSink<Entity, TCommand>? sink = null;
        if (target.IsValid) sink = target.GetStateUnchecked().EventSink as IEventSink<Entity, TCommand>;
        else if (target != default) return;
        if (sink is not null || MayHaveListeners) SendToListeners(target, command, sink);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Send<TEvent>(Entity target)
        where TEvent : SingletonEvent<TEvent>, new()
    {
        var sink = GetEventSink<TEvent>(target);
        if (sink is not null || !HasNoListeners<TEvent>()) {
            SendToListeners(target, SingletonEvent<TEvent>.Instance, sink);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Send<TEvent>(Entity target, scoped ref Outcome<Exception> result)
        where TEvent : SingletonEvent<TEvent>, new()
    {
        var sink = target.GetStateUnchecked().EventSink as IEventSink<Entity, TEvent>;
        SendToListeners(target, sink, ref result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IEventSink<Entity, TEvent>? GetEventSink<TEvent>(Entity target, bool validateOwner = false)
        where TEvent : IEvent
    {
        if (!World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        var owner = target.Owner;
        if (owner == null) return null;
        var sink = target.GetStateUnchecked().EventSink;
        if (!validateOwner && sink == null) return null;
        if (owner.Host.World is { } source && source != World) {
            throw new ArgumentException("The entity belongs to a different world.", nameof(target));
        }
        return sink as IEventSink<Entity, TEvent>;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void SendAddAndSet<TComponent>(Entity target)
    {
        if (!target.IsValid) return;
        Send<WorldEvents.Add<TComponent>>(target);
        if (target.IsValid) {
            Send<WorldEvents.Set<TComponent>>(target);
        }
    }

    public void AttachEventSink(Entity target, IEventSink<Entity> owner)
    {
        if (!World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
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
        GuardNotSending();
        if (World.Actor?.TryRunCleanup((Dispatcher: this, target),
            static (in item) => item.Dispatcher.DetachEntityListeners(item.target)) == true) return;
        DetachEntityListeners(target);
    }

    internal void DetachEntityListeners(Entity target)
    {
        if (!HasNoUntypedListeners) RetireTargetListeners(target);
        if (_eventSinks is { } sinks && target.GetStateUnchecked() is { } state
            && (state.EventSink != null ? target.References(state) : !target.IsValid)
            && sinks.Remove(state, out var token) && token.Value == state.Token) {
            state.EventSink = null;
        }
    }

    internal void DetachHostListeners(IReactiveEntityHost host, out Dictionary<Entity, bool>? candidates)
    {
        candidates = null;
        var targets = TargetListeners;
        if (targets is null && _eventSinks is null) return;
        if (host is IEntityRowSource { FixedRows: { } rows }) {
            var entities = rows.Entities;
            if (targets != null && _eventSinks is null && targets.Count < entities.Length) {
                foreach (EntityListeners listeners in targets) {
                    var entity = listeners.Target;
                    if (ReferenceEquals(entity.Host, host) && entity.Slot >= 0) DetachEntityListeners(entity);
                }
            }
            else {
                foreach (ref readonly var entity in entities) DetachEntityListeners(entity);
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
        if (!World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        base.Clear();
        if (_eventSinks is { } sinks) {
            foreach (var (state, token) in sinks) {
                if (state.Token == token.Value) state.EventSink = null;
            }
            _eventSinks = null;
        }
    }
}

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public abstract class AggregatorBase<TId> : ReactorBase where TId : notnull
{
    private readonly Dictionary<Entity, KeyGroup<TId>> _projections = [];
    private readonly Func<Entity, Entity, IndexChange> _releaseProjection;
    private QuerySubscription? _subscription;
    private KeyIndex<TId>? _index;
    private List<Entity>? _initialProjections;
    private HashSet<long>? _pendingAdditions;
    private Addition? _spare;
    private Entity _creatingProjection;
    private readonly Action<Entity, Entity> _removed;
    private readonly Action<Entity, Entity> _retire;

    protected AggregatorBase()
    {
        _removed = NotifyRemoved;
        _retire = (_, projection) => RetireEmptyGroup(projection);
        _releaseProjection = ReleaseProjection;
    }

    public Aggregation<TId> this[in TId id]
        => _index?.FindGroup(id) is { } group && group.Projection != default
            ? new(group) : throw new KeyNotFoundException();

    public bool TryGet(in TId id, out Entity aggrEntity)
    {
        aggrEntity = _index?.FindGroup(id)?.Projection ?? default;
        return aggrEntity != default;
    }

    public bool TryGetSingle(in TId id, out Entity member)
    {
        if (_index != null) return _index.TryGetSingle(id, out member);
        member = default;
        return false;
    }

    public bool TryGetKey(Entity member, [MaybeNullWhen(false)] out TId id)
    {
        if (_index != null) return _index.TryGetKey(member, out id);
        id = default;
        return false;
    }

    public IReadOnlySet<Entity> Members(in TId id)
        => _index?.FindGroup(id)?.Members ?? ImmutableHashSet<Entity>.Empty;

    public void Assign(Entity member, in TId id)
    {
        var world = EntityWorldOwner.Require(member);
        if (!IsAttachedTo(world)) ThrowNotRegistered();
        if (!world.IsOwnerThread) World.ThrowNotOwner();
        if (member.GetStateUnchecked().IsLeaving) throw new InvalidOperationException("The member is leaving its host.");
        if (member.Contains<Sid<TId>>()) member.SetSid(id);
        else member.Add(Sid.From(id));
    }

    public bool TryAssignUnique(Entity member, in TId id)
    {
        var world = EntityWorldOwner.Require(member);
        if (!IsAttachedTo(world)) ThrowNotRegistered();
        if (!world.IsOwnerThread) World.ThrowNotOwner();
        if (member.GetStateUnchecked().IsLeaving) return false;
        return _index!.TryAssignUnique(member, id);
    }

    protected virtual Entity CreateAggregationEntity(in Aggregation<TId> aggregation)
    {
        if (_creatingProjection != default) throw new InvalidOperationException("The group already has a pending projection.");
        var host = World.GetArrayHost<HList<Aggregation<TId>, EmptyHList>>();
        host.StageRow(out _creatingProjection, HList.From(aggregation));
        _creatingProjection.GetStateUnchecked().Publication = EntityState.PublicationStatus.Creating;
        return _creatingProjection;
    }

    public override void OnInitialize(World world)
    {
        base.OnInitialize(world);
        try {
            var index = _index = KeyIndex<TId>.Acquire(world);
            index.Attach(this);
            world.ComponentIndex<Aggregation<TId>>() += ReplaceProjection;
            _subscription = QuerySubscription.Index(world.Query<TypeUnion<Aggregation<TId>>>(), new Projections(this));
            if (index.Groups.Count != 0) _initialProjections = [];
            foreach (var (member, binding) in index.Snapshot()) {
                if (index.IsCurrent(member, binding.Revision)) Added(member, binding).Publish(member);
            }
            foreach (var entity in _projections.Keys.ToArray()) RetireEmptyGroup(entity);
            _initialProjections = null;
        }
        catch (Exception error) {
            var created = _initialProjections;
            _initialProjections = null;
            var failure = Outcome<Exception>.Failure(error)
                .Attempt((owner: this, world), static (in item) => item.owner.OnUninitialize(item.world));
            if (created != null) {
                for (var i = created.Count - 1; i >= 0; i--) {
                    failure = failure.Attempt(created[i], static (in entity) => {
                        if (entity.IsValid && entity.Contains<Aggregation<TId>>() && entity.Get<Aggregation<TId>>().Aggregator == null) {
                            entity.Destroy();
                        }
                    });
                }
            }
            failure.ThrowFailure();
        }
    }

    public override void OnUninitialize(World world)
    {
        if (!IsAttachedTo(world)) ThrowNotRegistered();
        if (!world.IsOwnerThread) World.ThrowNotOwner();
        var index = _index;
        _index = null;
        var subscription = _subscription;
        _subscription = null;
        _pendingAdditions = null;
        if (index?.Aggregator == this) {
            world.ComponentIndex<Aggregation<TId>>() -= ReplaceProjection;
            index.Aggregator = null;
        }
        var result = Outcome<Exception>.Success;
        if (subscription != null) result = result.Attempt(subscription.Dispose);
        foreach (var (entity, group) in _projections) {
            group.Unbind();
            if (entity.IsValid && entity.GetStateUnchecked().Publication == EntityState.PublicationStatus.Queued) {
                result = world.RollbackEntity(entity, null, result);
            }
            if (group.Count == 0) index!.Retire(group);
        }
        _projections.Clear();
        if (index != null) result = result.Attempt((index, world), static (in item) => item.index.Release(item.world));
        result.Attempt(() => base.OnUninitialize(world)).ThrowIfFailed();
    }

    private readonly struct Projections(AggregatorBase<TId> owner) : IEntityIndex
    {
        public IndexChange Add(Entity entity, IReactiveEntityHost? source, bool defer)
        {
            owner.BindProjection(entity);
            return default;
        }

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
            => defer ? new(entity, null, owner._releaseProjection) : owner.ReleaseProjection(entity, entity);
    }

    private void ReplaceProjection(Entity entity, Aggregation<TId> previous, Aggregation<TId> current)
    {
        if (!_projections.TryGetValue(entity, out var group) || current.IsBoundTo(group)) return;
        entity.Get<Aggregation<TId>>() = new(group);
        throw new InvalidOperationException("Cannot replace the identity of a registered aggregation.");
    }

    private void BindProjection(Entity entity)
    {
        if (_projections.ContainsKey(entity)) return;
        var id = entity.Get<Aggregation<TId>>().Id;
        var index = _index!;
        var group = index.GetGroup(id);
        if (!typeof(TId).IsPrimitive && (_index != index || !entity.IsValid || !entity.ContainsUnchecked<Aggregation<TId>>())) {
            index.Retire(group);
            return;
        }
        if (group.Projection == entity) return;
        if (group.Projection != default) throw new InvalidOperationException("This key already has a group entity.");
        BindProjection(entity, group);
        entity.Get<Aggregation<TId>>() = new(group);
    }

    private void BindProjection(Entity entity, KeyGroup<TId> group)
    {
        group.Projection = entity;
        group.Owner = this;
        _projections.Add(entity, group);
        _initialProjections?.Add(entity);
    }

    private IndexChange ReleaseProjection(Entity entity, Entity _)
    {
        if (_projections.Remove(entity, out var group)) {
            group.Unbind();
            if (group.Count == 0) _index!.Retire(group);
        }
        return default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Observes<TEvent>(Entity group) where TEvent : struct, IEvent
        => group.GetStateUnchecked().EventSink is not null || !World.Dispatcher.HasNoListeners<TEvent>();

    internal IndexChange Added(Entity member, KeyIndex<TId>.Binding binding, bool defer = false)
    {
        if (!defer || binding.Group!.Projection != default) return PrepareAddition(member, binding, defer);
        var pending = RentAddition();
        pending.Binding = binding;
        return new(default, null, pending.Commit);
    }

    private Addition RentAddition()
    {
        var pending = _spare ?? new Addition(this);
        _spare = null;
        pending.Registration = _subscription;
        return pending;
    }

    private sealed class Addition
    {
        private readonly AggregatorBase<TId> _owner;
        public readonly Func<Entity, Entity, IndexChange> Commit;
        public readonly Action<Entity, Entity> Notify;
        public QuerySubscription? Registration;
        public KeyIndex<TId>.Binding Binding;
        public IWorldEntityHost? Created;

        public Addition(AggregatorBase<TId> owner)
        {
            _owner = owner;
            Commit = Prepare;
            Notify = Publish;
        }

        private IndexChange Prepare(Entity member, Entity _)
        {
            var binding = Binding;
            var registration = Registration;
            Release();
            return _owner._subscription == registration && _owner._index!.IsCurrent(member, binding.Revision)
                ? _owner.PrepareAddition(member, binding, defer: true) : default;
        }

        private void Publish(Entity member, Entity target)
        {
            var revision = Binding.Revision;
            var created = Created;
            var registration = Registration;
            Release();
            var result = Outcome<Exception>.Success;
            if (created != null && target.Host == created && target.GetStateUnchecked().Publication == EntityState.PublicationStatus.Queued) {
                if (_owner._subscription != registration) {
                    created.World.RollbackEntity(target, null, result).ThrowIfFailed();
                    return;
                }
                result = result.Attempt((created, target), static (in item) => item.created.Publish(item.target));
            }
            if (_owner._subscription == registration) {
                _owner._pendingAdditions!.Remove(revision);
                if (_owner._index!.IsCurrent(member, revision) && _owner._projections.ContainsKey(target)
                    && !member.GetStateUnchecked().Releasing && _owner.Observes<Aggregation<TId>.EntityAdded>(target)) {
                    result = result.Attempt((_owner.World, target, member), static (in item) =>
                        item.World.Dispatcher.Dispatch(item.target, new Aggregation<TId>.EntityAdded(item.member)));
                }
            }
            result.ThrowIfFailed();
        }

        private void Release()
        {
            Registration = null;
            Binding = default;
            Created = null;
            _owner._spare = this;
        }
    }

    private IndexChange PrepareAddition(Entity member, KeyIndex<TId>.Binding binding, bool defer)
    {
        if (member.GetStateUnchecked().Releasing) {
            WaitForRelease(member, member, binding);
            return default;
        }
        var projection = binding.Group!.Projection;
        var create = projection == default;
        if (create) {
            projection = CreateProjection(member, binding, out var result);
            if (!result.IsSuccess) {
                if (!projection.IsValid) result.ThrowFailure();
                return FailedAddition(result, PendingAddition(projection, binding));
            }
            if (projection == default) return default;
        }

        var state = projection.GetStateUnchecked();
        if (state.Publication == EntityState.PublicationStatus.Queued) {
            var host = (IWorldEntityHost)state.Host!;
            if (create && !defer && _subscription is IEntityIndex index && !host.HasCreationObserversExcept(index)
                && !Observes<Aggregation<TId>.EntityAdded>(projection)) {
                state.Publication = EntityState.PublicationStatus.Published;
                return default;
            }
            return PendingAddition(projection, binding, host);
        }
        if (state.Releasing) {
            WaitForRelease(projection, member, binding);
            return default;
        }
        return Observes<Aggregation<TId>.EntityAdded>(projection) ? PendingAddition(projection, binding) : default;
    }

    private static IndexChange FailedAddition(Outcome<Exception> result, IndexChange addition)
        => new(default, (member, _) => result.Attempt((member, addition),
            static (in item) => item.addition.Publish(item.member)).ThrowFailure());

    private IndexChange PendingAddition(Entity projection, KeyIndex<TId>.Binding binding, IWorldEntityHost? created = null)
    {
        (_pendingAdditions ??= []).Add(binding.Revision);
        var pending = RentAddition();
        pending.Binding = binding;
        pending.Created = created;
        return new(projection, pending.Notify);
    }

    internal IndexChange Removal(KeyIndex<TId>.Binding binding, Entity projection)
    {
        var empty = binding.Group!.Count == 0;
        if (_pendingAdditions?.Contains(binding.Revision) == true) {
            return empty ? new(projection, _retire) : default;
        }
        return empty || Observes<Aggregation<TId>.EntityRemoved>(projection) ? new(projection, _removed) : default;
    }

    private void WaitForRelease(Entity releasing, Entity member, KeyIndex<TId>.Binding binding)
    {
        var registration = _subscription;
        var pending = _pendingAdditions ??= [];
        if (!pending.Add(binding.Revision)) return;
        ((IWorldEntityHost)releasing.Host).AfterRelease(releasing, () => {
            pending.Remove(binding.Revision);
            if (_subscription == registration && _index!.IsCurrent(member, binding.Revision)) {
                Added(member, binding).Publish(member);
            }
        });
    }

    private Entity CreateProjection(Entity member, KeyIndex<TId>.Binding binding, out Outcome<Exception> result)
    {
        var group = binding.Group!;
        var registration = _subscription;
        var world = World;
        var previous = _creatingProjection;
        _creatingProjection = default;
        result = Outcome<Exception>.Success;
        var current = false;
        try {
            var created = CreateAggregationEntity(new Aggregation<TId>(group));
            current = _subscription == registration && _index!.IsCurrent(member, binding.Revision);
            if (current && created.IsValid) AcceptProjection(created, group);
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }

        var pending = _creatingProjection;
        _creatingProjection = previous;
        if (pending.IsValid) {
            result = world.RollbackEntity(pending, null, result);
        }
        if (!result.IsSuccess || pending != default) {
            current = _subscription == registration && _index!.IsCurrent(member, binding.Revision);
        }
        return current ? group.Projection : default;
    }

    private void AcceptProjection(Entity created, KeyGroup<TId> group)
    {
        if (created != _creatingProjection) {
            if (created != group.Projection) {
                throw new InvalidOperationException("The factory returned an entity outside the requested group.");
            }
            return;
        }

        var state = created.GetStateUnchecked();
        if (state.Publication == EntityState.PublicationStatus.Creating) {
            if (group.Projection != default) return;
            BindProjection(created, group);
            state.Publication = EntityState.PublicationStatus.Queued;
        }
        else {
            if (group.Projection != created) return;
            state.Publication = EntityState.PublicationStatus.Published;
        }
        _creatingProjection = default;
    }

    internal void Changed(Entity member, Entity previous, long revision, KeyIndex<TId>.Binding binding)
    {
        var notified = _pendingAdditions?.Contains(revision) != true;
        var result = Outcome<Exception>.Success;
        IndexChange addition = default;
        try {
            addition = PrepareAddition(member, binding, defer: true);
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        if (previous != default && _projections.ContainsKey(previous)) {
            var removal = new IndexChange(previous, notified ? _removed : _retire);
            result = result.Attempt((member, removal), static (in item) => item.removal.Publish(item.member));
        }
        if (addition.Notify != null) {
            result = result.Attempt((member, addition), static (in item) => item.addition.Publish(item.member));
        }
        result.ThrowIfFailed();
    }

    private void NotifyRemoved(Entity member, Entity projection)
    {
        if (!_projections.TryGetValue(projection, out var group)) return;
        if (!Observes<Aggregation<TId>.EntityRemoved>(projection)) {
            if (group.Count == 0) RetireProjection(projection);
            return;
        }
        var result = Outcome<Exception>.Success;
        try {
            World.Dispatcher.Dispatch(projection, new Aggregation<TId>.EntityRemoved(member));
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        if (group.Count == 0) {
            result = result.Attempt((owner: this, projection), static (in item) => item.owner.RetireEmptyGroup(item.projection));
        }
        result.ThrowIfFailed();
    }

    private void RetireEmptyGroup(Entity entity)
    {
        if (!_projections.TryGetValue(entity, out var group) || group.Count != 0) return;
        RetireProjection(entity);
    }

    private void RetireProjection(Entity entity)
    {
        if (World.Dispatcher.IsSending) RetireAfterSend(this, entity);
        else entity.Destroy();

        static void RetireAfterSend(AggregatorBase<TId> owner, Entity pending)
            => owner.World.Dispatcher.RunAfterSend(() => owner.RetireEmptyGroup(pending));
    }
}

public class Aggregator<TId> : AggregatorBase<TId> where TId : notnull;

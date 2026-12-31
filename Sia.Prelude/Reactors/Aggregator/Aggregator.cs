using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public abstract class AggregatorBase<TId> : ReactorBase<TypeUnion<Sid<TId>>>
    where TId : notnull, IEquatable<TId>
{
    private QuerySubscription? _groupSubscription;
    private readonly Dictionary<TId, Entity> _groups = [];
    private readonly Stack<EntitySet> _groupPool = new();
    private readonly Func<Entity, Entity, bool> _commitRemoval;
    private readonly Action<Entity, Entity> _notifyAdded;
    private readonly Action<Entity, Entity> _notifyRemoved;

    protected AggregatorBase()
    {
        _commitRemoval = CommitRemoval;
        _notifyAdded = NotifyAdded;
        _notifyRemoved = NotifyRemoved;
    }

    public Aggregation<TId> this[in TId component] => _groups[component].Get<Aggregation<TId>>();

    public bool TryGet(in TId id, out Entity aggrEntity)
        => _groups.TryGetValue(id, out aggrEntity);

    protected abstract Entity CreateAggregationEntity(in Aggregation<TId> aggregation);

    protected override QuerySubscription Subscribe(IReactiveEntityQuery query)
    {
        _groupSubscription = QuerySubscription.Index(World.Query<TypeUnion<Aggregation<TId>>>(), new Groups(this));
        World.ComponentIndex<Sid<TId>>() += OnEntityIdChanged;
        return QuerySubscription.Index(query, new Members(this));
    }

    public override void OnInitialize(World world)
    {
        base.OnInitialize(world);
        try {
            // Only previously populated groups retain a set across detach and replay.
            List<Entity>? empty = null;
            foreach (var entity in _groups.Values) {
                if (entity.Get<Aggregation<TId>>()._group is { Count: 0 }) (empty ??= []).Add(entity);
            }
            if (empty is not null) {
                foreach (var entity in empty) RemoveEmptyAggregation(entity);
            }
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt((owner: this, world), static (in item) => item.owner.OnUninitialize(item.world))
                .ThrowFailure();
        }
    }

    public override void OnUninitialize(World world)
    {
        EnsureRegistration(world);
        world.ComponentIndex<Sid<TId>>() -= OnEntityIdChanged;
        var groupSubscription = _groupSubscription;
        _groupSubscription = null;
        var result = Outcome<Exception>.Success.Attempt(() => base.OnUninitialize(world));
        if (groupSubscription is not null) result = result.Attempt(groupSubscription.Dispose);
        foreach (var entity in _groups.Values) {
            if (!entity.IsValid) continue;
            ref var aggr = ref entity.GetOrNullRef<Aggregation<TId>>();
            if (Unsafe.IsNullRef(ref aggr) || aggr.Aggregator != this) continue;
            aggr._group?.Clear();
            aggr.First = default;
            aggr.Aggregator = null;
        }
        _groups.Clear();
        result.ThrowIfFailed();
    }

    private readonly struct Groups(AggregatorBase<TId> owner) : IEntityIndex
    {
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
        {
            ref var aggr = ref entity.Get<Aggregation<TId>>();
            if (owner._groups.TryAdd(aggr.Id, entity)) aggr.Aggregator = owner;
            return default;
        }

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            ref var aggr = ref entity.Get<Aggregation<TId>>();
            if (aggr.Aggregator != owner) return default;
            if (defer) {
                return owner.DeferGroupRemoval(entity, aggr);
            }
            owner.ReleaseGroup(ref aggr);
            return default;
        }
    }

    private readonly struct Members(AggregatorBase<TId> owner) : IEntityIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
            => owner.AddMember(entity, entity.Get<Sid<TId>>().Value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            var id = entity.Get<Sid<TId>>().Value;
            if (!owner._groups.TryGetValue(id, out var current)) return default;
            if (defer) return new(current, owner._notifyRemoved, owner._commitRemoval);
            return owner.CommitRemoval(entity, current) ? new(current, owner._notifyRemoved) : default;
        }
    }

    private IndexChange DeferGroupRemoval(Entity entity, Aggregation<TId> removed)
        => new(entity, null, (_, group) => {
            if (_groups.TryGetValue(removed.Id, out var current) && current == group) {
                ReleaseGroup(ref removed);
            }
            return false;
        });

    private void ReleaseGroup(ref Aggregation<TId> aggr)
    {
        _groups.Remove(aggr.Id);
        var group = aggr._group;
        aggr._group = null;
        aggr.First = default;
        aggr.Aggregator = null;
        if (group is null) return;
        if (group.Count != 0) group.Clear();
        if (!group.Exposed && group.Generation != uint.MaxValue) {
            group.Generation++;
            _groupPool.Push(group);
        }
    }

    private void OnEntityIdChanged(Entity entity, Sid<TId> previous, Sid<TId> current)
    {
        if (current.Value.Equals(previous.Value)) return;

        if (!_groups.TryGetValue(previous.Value, out var previousGroup) || !CommitRemoval(entity, previousGroup)) {
            AddMember(entity, current.Value).Publish(entity);
            return;
        }

        IndexChange addition;
        try {
            addition = AddMember(entity, current.Value);
        }
        catch (Exception error) {
            addition = Outcome<Exception>.Failure(error)
                .Attempt((owner: this, previousGroup), static (in item) => item.owner.RemoveEmptyAggregation(item.previousGroup))
                .ThrowFailure<IndexChange>();
        }

        var result = Outcome<Exception>.Success;
        if (previousGroup.IsValid) {
            result = result.Attempt((owner: this, entity, previousGroup),
                static (in item) => item.owner.NotifyRemoved(item.entity, item.previousGroup));
        }
        if (addition.Group.IsValid) {
            result = result.Attempt((entity, addition), static (in item) => item.addition.Publish(item.entity));
        }
        result.ThrowIfFailed();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasObservers<TEvent>(Entity group) where TEvent : struct, IEvent
        => group.GetStateUnchecked().EventSink is not null || !World.Dispatcher.HasNoListeners<TEvent>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IndexChange AddMember(Entity entity, in TId id)
    {
        if (entity.GetStateUnchecked().Releasing) {
            DeferAddition(entity, entity, id);
            return default;
        }
        if (_groups.TryGetValue(id, out var current)) {
            if (current.GetStateUnchecked().Releasing) {
                DeferAddition(current, entity, id);
                return default;
            }
            ref var aggr = ref current.Get<Aggregation<TId>>();
            var group = aggr._group ??= _groupPool.TryPop(out var pooled) ? pooled : [];
            if (!group.Add(entity)) return default;
            if (group.Count == 1) aggr.First = entity;
        }
        else {
            current = CreateGroup(entity, id);
            if (!current.IsValid) return default;
        }

        return HasObservers<Aggregation<TId>.EntityAdded>(current) ? new(current, _notifyAdded) : default;
    }

    private void DeferAddition(Entity releasing, Entity entity, TId id)
    {
        var subscription = _groupSubscription;
        ((IWorldEntityHost)releasing.Host).AfterRelease(releasing, () => {
            if (_groupSubscription == subscription && Matches(entity, id)) AddMember(entity, id).Publish(entity);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Entity CreateGroup(Entity entity, in TId id)
    {
        var members = _groupPool.TryPop(out var pooled) ? pooled : new EntitySet();
        members.Add(entity);
        var initial = new Aggregation<TId> { Id = id, First = entity, _group = members };
        var versionBefore = World.Version;
        var group = CreateAggregationEntity(initial);
        if (!group.IsValid || !members.Contains(entity)) return default;

        _groups.TryGetValue(id, out var active);
        return active == group && World.Version == versionBefore
            ? group : ReconcileGroup(group, active, initial);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Entity ReconcileGroup(Entity group, Entity active, in Aggregation<TId> initial)
    {
        var entity = initial.First;
        var id = initial.Id;
        if (active == default) {
            // A host listener can create a group before the query has attached to the new host.
            ref var aggr = ref group.GetOrNullRef<Aggregation<TId>>();
            if (_groupSubscription is null || Unsafe.IsNullRef(ref aggr) || aggr._group != initial._group) return default;
            _groups.Add(id, group);
            aggr.Aggregator = this;
        }
        else if (active != group) {
            group.Destroy();
            if (Matches(entity, id)) AddMember(entity, id).Publish(entity);
            return default;
        }

        if (Matches(entity, id)) return group;
        if (CommitRemoval(entity, group)) RemoveEmptyAggregation(group);
        return default;
    }

    private static bool Matches(Entity member, in TId id)
    {
        if (!member.IsValid) return false;
        ref var sid = ref member.GetOrNullRef<Sid<TId>>();
        return !Unsafe.IsNullRef(ref sid) && id.Equals(sid.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CommitRemoval(Entity entity, Entity current)
    {
        if (!current.IsValid) return false;
        ref var aggr = ref current.GetOrNullRef<Aggregation<TId>>();
        if (Unsafe.IsNullRef(ref aggr) || aggr.Aggregator != this
            || aggr._group is not { } group || !group.Remove(entity)) return false;
        if (aggr.First == entity) aggr.First = group.Count == 0 ? default : group.First;
        return group.Count == 0 || HasObservers<Aggregation<TId>.EntityRemoved>(current);
    }

    private void NotifyAdded(Entity entity, Entity current)
    {
        if (!entity.IsValid || entity.GetStateUnchecked().Releasing) return;
        ref var aggr = ref current.GetOrNullRef<Aggregation<TId>>();
        if (!Unsafe.IsNullRef(ref aggr) && aggr.Aggregator == this && aggr._group?.Contains(entity) == true) {
            World.Dispatcher.Dispatch(current, new Aggregation<TId>.EntityAdded(entity));
        }
    }

    private void NotifyRemoved(Entity entity, Entity current)
    {
        ref var aggr = ref current.GetOrNullRef<Aggregation<TId>>();
        if (Unsafe.IsNullRef(ref aggr) || aggr.Aggregator != this) return;
        var group = aggr._group;
        try {
            World.Dispatcher.Dispatch(current, new Aggregation<TId>.EntityRemoved(entity));
        }
        finally {
            if (group is not { Count: > 0 }) RemoveEmptyAggregation(current);
        }
    }

    private void RemoveEmptyAggregation(Entity entity)
    {
        if (!entity.IsValid) return;
        ref var aggr = ref entity.GetOrNullRef<Aggregation<TId>>();
        if (Unsafe.IsNullRef(ref aggr) || aggr.Aggregator != this || aggr._group is not { Count: 0 }) return;
        if (World.Dispatcher.IsSending) {
            static void Defer(AggregatorBase<TId> owner, Entity pending)
                => owner.World.Dispatcher.RunAfterSend(() => owner.RemoveEmptyAggregation(pending));
            Defer(this, entity);
            return;
        }
        entity.Destroy();
    }
}

public class Aggregator<TId> : AggregatorBase<TId>
    where TId : notnull, IEquatable<TId>
{
    protected override Entity CreateAggregationEntity(in Aggregation<TId> aggregation)
        => World.Create(HList.From(aggregation));
}

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public abstract class AggregatorBase<TId> : ReactorBase
    where TId : notnull, IEquatable<TId>
{
    private QuerySubscription? _aggregations;
    private QuerySubscription? _members;
    private readonly Dictionary<TId, Entity> _aggrs = [];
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

    public Aggregation<TId> this[in TId component] => _aggrs[component].Get<Aggregation<TId>>();

    public override void OnInitialize(World world)
    {
        base.OnInitialize(world);
        try {
            _aggregations = QuerySubscription.Index(
                world.Query<TypeUnion<Aggregation<TId>>>(),
                OnAggregationCreated, OnAggregationReleased);
            Listen<Sid<TId>.SetValue>(OnEntityIdChanged);
            _members = QuerySubscription.Index(
                world.Query<TypeUnion<Sid<TId>>>(),
                entity => AddMember(entity, entity.Get<Sid<TId>>().Value), OnEntityRemoved);

            // Only previously populated groups retain a set across detach and replay.
            List<Entity>? empty = null;
            foreach (var entity in _aggrs.Values) {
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
        var members = _members;
        _members = null;
        var aggregations = _aggregations;
        _aggregations = null;
        var result = Outcome<Exception>.Success.Attempt(() => base.OnUninitialize(world));
        if (members is not null) result = result.Attempt(members.Dispose);
        if (aggregations is not null) result = result.Attempt(aggregations.Dispose);
        foreach (var entity in _aggrs.Values) {
            if (!entity.IsValid) continue;
            ref var aggr = ref entity.GetOrNullRef<Aggregation<TId>>();
            if (Unsafe.IsNullRef(ref aggr) || aggr.Aggregator != this) continue;
            aggr._group?.Clear();
            aggr.First = default;
            aggr.Aggregator = null;
        }
        _aggrs.Clear();
        result.ThrowIfFailed();
    }

    private IndexChange OnAggregationCreated(Entity entity)
    {
        ref var aggr = ref entity.Get<Aggregation<TId>>();
        if (_aggrs.TryAdd(aggr.Id, entity)) aggr.Aggregator = this;
        return default;
    }

    private IndexChange OnAggregationReleased(Entity entity)
    {
        ref var aggr = ref entity.Get<Aggregation<TId>>();
        if (aggr.Aggregator != this) return default;
        if (entity.GetStateUnchecked().NotifyingMigration) {
            return RemoveAggregation(entity, aggr);
        }
        ReleaseGroup(ref aggr);
        return default;

        IndexChange RemoveAggregation(Entity target, Aggregation<TId> removed)
            => new(target, null, (_, group) => {
                if (_aggrs.TryGetValue(removed.Id, out var current) && current == group) {
                    ReleaseGroup(ref removed);
                }
                return false;
            });
    }

    private void ReleaseGroup(ref Aggregation<TId> aggr)
    {
        _aggrs.Remove(aggr.Id);
        if (aggr._group is { } group) {
            if (group.Count != 0) group.Clear();
            _groupPool.Push(group);
            aggr._group = null;
        }
        aggr.First = default;
        aggr.Aggregator = null;
    }

    public bool TryGet(in TId id, [MaybeNullWhen(false)] out Entity aggrEntity)
        => _aggrs.TryGetValue(id, out aggrEntity);

    private bool OnEntityIdChanged(Entity entity, in Sid<TId>.SetValue e)
    {
        var sid = entity.Get<Sid<TId>>();
        if (sid.Value.Equals(sid.Previous)) return false;

        if (!_aggrs.TryGetValue(sid.Previous!, out var previous) || !CommitRemoval(entity, previous)) {
            AddMember(entity, sid.Value).Publish(entity);
            return false;
        }

        IndexChange addition;
        try {
            addition = AddMember(entity, sid.Value);
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt((owner: this, previous), static (in item) => item.owner.RemoveEmptyAggregation(item.previous))
                .ThrowFailure();
            throw;
        }

        var result = Outcome<Exception>.Success;
        if (previous.IsValid) {
            result = result.Attempt((owner: this, entity, previous),
                static (in item) => item.owner.NotifyRemoved(item.entity, item.previous));
        }
        if (addition.Group.IsValid) {
            result = result.Attempt((entity, addition), static (in item) => item.addition.Publish(item.entity));
        }
        result.ThrowIfFailed();
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasObservers<TEvent>(Entity group) where TEvent : IEvent
        => group.GetStateUnchecked().EventSink is not null || !World.Dispatcher.HasNoListeners<TEvent>();

    private IndexChange OnEntityRemoved(Entity entity)
    {
        var id = entity.Get<Sid<TId>>().Value;
        return _aggrs.TryGetValue(id, out var current) ? new(current, _notifyRemoved, _commitRemoval) : default;
    }

    protected abstract Entity CreateAggregationEntity(in Aggregation<TId> aggregation);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IndexChange AddMember(Entity entity, in TId id)
    {
        if (_aggrs.TryGetValue(id, out var current)) {
            ref var aggr = ref current.Get<Aggregation<TId>>();
            var group = aggr._group ??= _groupPool.TryPop(out var pooled) ? pooled : [];
            if (!group.Add(entity)) return default;
            if (group.Count == 1) aggr.First = entity;
        }
        else {
            var members = _groupPool.TryPop(out var pooled) ? pooled : new EntitySet();
            members.Add(entity);
            current = CreateAggregationEntity(new() { Id = id, First = entity, _group = members });
            if (!members.Contains(entity) || !_aggrs.TryGetValue(id, out var active) || active != current) return default;
        }

        return HasObservers<Aggregation<TId>.EntityAdded>(current) ? new(current, _notifyAdded) : default;
    }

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
            World.Dispatcher.Send(current, new Aggregation<TId>.EntityAdded(entity));
        }
    }

    private void NotifyRemoved(Entity entity, Entity current)
    {
        ref var aggr = ref current.GetOrNullRef<Aggregation<TId>>();
        if (Unsafe.IsNullRef(ref aggr) || aggr.Aggregator != this) return;
        try {
            World.Dispatcher.Send(current, new Aggregation<TId>.EntityRemoved(entity));
        }
        finally {
            RemoveEmptyAggregation(current);
        }
    }

    private void RemoveEmptyAggregation(Entity entity)
    {
        if (!entity.IsValid) return;
        ref var aggr = ref entity.GetOrNullRef<Aggregation<TId>>();
        if (!Unsafe.IsNullRef(ref aggr) && aggr.Aggregator == this && aggr.Count == 0) {
            ReleaseGroup(ref aggr);
            entity.Destroy();
        }
    }
}

public class Aggregator<TId> : AggregatorBase<TId>
    where TId : notnull, IEquatable<TId>
{
    protected override Entity CreateAggregationEntity(in Aggregation<TId> aggregation)
        => World.Create(HList.From(aggregation));
}

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public abstract class AggregatorBase<TId> : ReactorBase<TypeUnion<Sid<TId>>>
    where TId : notnull, IEquatable<TId>
{
    private QuerySubscription? _aggregationSubscription;
    private readonly Dictionary<TId, Entity> _aggrs = [];
    private readonly Stack<EntitySet> _groupPool = new();

    public Aggregation<TId> this[in TId component] => _aggrs[component].Get<Aggregation<TId>>();

    public override void OnInitialize(World world)
    {
        try {
            _aggregationSubscription = new QuerySubscription(
                world.Query<TypeUnion<Aggregation<TId>>>(),
                OnAggregationCreated, OnAggregationReleased, maintainIndex: true);
            base.OnInitialize(world, maintainIndex: true);
            Listen<Sid<TId>.SetValue>(OnEntityIdChanged);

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
        var subscription = _aggregationSubscription;
        _aggregationSubscription = null;
        var result = Outcome<Exception>.Success.Attempt(() => base.OnUninitialize(world));
        if (subscription is not null) result = result.Attempt(subscription.Dispose);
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

    private void OnAggregationCreated(Entity entity)
    {
        ref var aggr = ref entity.Get<Aggregation<TId>>();
        if (_aggrs.TryAdd(aggr.Id, entity)) aggr.Aggregator = this;
    }

    private void OnAggregationReleased(Entity entity)
    {
        ref var aggr = ref entity.Get<Aggregation<TId>>();
        if (aggr.Aggregator == this) ReleaseGroup(ref aggr);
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
        var previous = entity.Get<Sid<TId>>().Previous!;
        RemoveFromAggregation(entity, previous);
        ref var current = ref GetCurrentSid(entity);
        if (!Unsafe.IsNullRef(ref current)) AddToAggregation(entity, current.Value);
        return false;
    }

    private ref Sid<TId> GetCurrentSid(Entity entity)
    {
        if (_aggregationSubscription is null || !entity.IsValid || entity.GetStateUnchecked().Releasing) {
            return ref Unsafe.NullRef<Sid<TId>>();
        }
        return ref entity.GetOrNullRef<Sid<TId>>();
    }

    protected override void OnEntityAdded(Entity entity)
    {
        var id = entity.Get<Sid<TId>>().Value;
        AddToAggregation(entity, id);
    }

    protected override void OnEntityRemoved(Entity entity)
    {
        var id = entity.Get<Sid<TId>>().Value;
        RemoveFromAggregation(entity, id);
    }

    protected abstract Entity CreateAggregationEntity(in TId id);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddToAggregation(Entity entity, in TId id)
    {
        if (!_aggrs.TryGetValue(id, out var aggrEntity)) {
            aggrEntity = CreateAggregationEntity(id);
            ref var current = ref GetCurrentSid(entity);
            if (Unsafe.IsNullRef(ref current) || !EqualityComparer<TId>.Default.Equals(current.Value, id)) {
                RemoveEmptyAggregation(aggrEntity);
                return;
            }
            if (!_aggrs.TryGetValue(id, out aggrEntity)) return;
        }

        ref var aggr = ref aggrEntity.Get<Aggregation<TId>>();
        var group = aggr._group ??= _groupPool.TryPop(out var pooled) ? pooled : [];
        if (!group.Add(entity)) return;
        if (group.Count == 1) aggr.First = entity;
        World.Send(aggrEntity, new Aggregation<TId>.EntityAdded(entity));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveFromAggregation(Entity entity, in TId id)
    {
        if (!_aggrs.TryGetValue(id, out var aggrEntity)) {
            return;
        }

        ref var current = ref aggrEntity.Get<Aggregation<TId>>();
        var group = current._group;
        var first = current.First;
        if (group is null || !group.Remove(entity)) {
            return;
        }
        World.Send(aggrEntity, new Aggregation<TId>.EntityRemoved(entity));

        if (first != entity && group.Count != 0) return;
        if (!aggrEntity.IsValid) return;
        ref var aggr = ref aggrEntity.GetOrNullRef<Aggregation<TId>>();
        if (Unsafe.IsNullRef(ref aggr) || aggr._group != group) return;

        if (group.Count == 0) DestroyAggregation(aggrEntity, ref aggr);
        else if (aggr.First == entity) aggr.First = group.First;
    }

    private void RemoveEmptyAggregation(Entity entity)
    {
        if (!entity.IsValid) return;
        ref var aggr = ref entity.GetOrNullRef<Aggregation<TId>>();
        if (!Unsafe.IsNullRef(ref aggr) && aggr.Aggregator == this && aggr.Count == 0) {
            DestroyAggregation(entity, ref aggr);
        }
    }

    private void DestroyAggregation(Entity entity, ref Aggregation<TId> aggr)
    {
        ReleaseGroup(ref aggr);
        entity.Destroy();
    }
}

public class Aggregator<TId> : AggregatorBase<TId>
    where TId : notnull, IEquatable<TId>
{
    protected override Entity CreateAggregationEntity(in TId id)
        => World.Create(HList.From(new Aggregation<TId> { Id = id }));
}

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public abstract class AggregatorBase<TId> : ReactorBase where TId : notnull
{
    private readonly Dictionary<Entity, KeyGroup<TId>> _projections = [];
    private readonly Func<Entity, Entity, bool> _releaseProjection;
    private QuerySubscription? _subscription;
    private KeyIndex<TId>? _index;
    private List<Entity>? _initialProjections;
    private HashSet<long>? _pendingAdditions;
    internal readonly Action<Entity, Entity> Removed;

    protected AggregatorBase()
    {
        Removed = NotifyRemoved;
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
        if (!IsAttachedTo(world)) throw new InvalidOperationException("The reactor is not registered with this world.");
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        if (member.GetStateUnchecked().IsLeaving) throw new InvalidOperationException("The member is leaving its host.");
        if (member.Contains<Sid<TId>>()) member.SetSid(id);
        else member.Add(Sid.From(id));
    }

    public bool TryAssignUnique(Entity member, in TId id)
    {
        var world = EntityWorldOwner.Require(member);
        if (!IsAttachedTo(world)) throw new InvalidOperationException("The reactor is not registered with this world.");
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        if (member.GetStateUnchecked().IsLeaving) return false;
        return _index!.TryAssignUnique(member, id);
    }

    protected abstract Entity CreateAggregationEntity(in Aggregation<TId> aggregation);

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
        if (!IsAttachedTo(world)) throw new InvalidOperationException("The reactor is not registered with this world.");
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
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
        foreach (var group in _projections.Values) {
            group.Unbind();
            if (group.Count == 0) index!.Retire(group);
        }
        _projections.Clear();
        if (index != null) result = result.Attempt((index, world), static (in item) => item.index.Release(item.world));
        result.Attempt(() => base.OnUninitialize(world)).ThrowIfFailed();
    }

    private readonly struct Projections(AggregatorBase<TId> owner) : IEntityIndex
    {
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
        {
            owner.BindProjection(entity);
            return default;
        }

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            if (defer) return new(entity, null, owner._releaseProjection);
            owner.ReleaseProjection(entity, entity);
            return default;
        }
    }

    private void ReplaceProjection(Entity entity, Aggregation<TId> previous, Aggregation<TId> current)
    {
        if (!_projections.TryGetValue(entity, out var group) || current.IsBoundTo(group)) return;
        entity.Get<Aggregation<TId>>() = new(group);
        throw new InvalidOperationException("Cannot replace the identity of a registered aggregation.");
    }

    private void BindProjection(Entity entity)
    {
        var id = entity.Get<Aggregation<TId>>().Id;
        var index = _index!;
        var group = index.GetGroup(id);
        if (!typeof(TId).IsPrimitive && (_index != index || !entity.IsValid || !entity.ContainsUnchecked<Aggregation<TId>>())) {
            index.Retire(group);
            return;
        }
        if (group.Projection == entity) return;
        if (group.Projection != default) throw new InvalidOperationException("This key already has a group entity.");
        group.Projection = entity;
        group.Owner = this;
        _projections.Add(entity, group);
        _initialProjections?.Add(entity);
        entity.Get<Aggregation<TId>>() = new(group);
    }

    private bool ReleaseProjection(Entity entity, Entity _)
    {
        if (_projections.Remove(entity, out var group)) {
            group.Unbind();
            if (group.Count == 0) _index!.Retire(group);
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Observes<TEvent>(Entity group) where TEvent : struct, IEvent
        => group.GetStateUnchecked().EventSink is not null || !World.Dispatcher.HasNoListeners<TEvent>();

    internal IndexChange Added(Entity member, KeyIndex<TId>.Binding binding)
    {
        var group = binding.Group!;
        var projection = group.Projection;
        if (member.GetStateUnchecked().Releasing) {
            WaitForRelease(member, member, binding);
            return default;
        }
        if (projection == default) {
            projection = CreateProjection(member, binding);
            if (projection == default) return default;
        }
        if (projection.GetStateUnchecked().Releasing) {
            WaitForRelease(projection, member, binding);
            return default;
        }
        return Observes<Aggregation<TId>.EntityAdded>(projection) ? PendingAddition(projection, binding.Revision) : default;
    }

    private IndexChange PendingAddition(Entity projection, long revision)
    {
        var registration = _subscription;
        return new(projection, (member, target) => {
            if (_subscription == registration && _index!.IsCurrent(member, revision)
                && _projections.ContainsKey(target) && !member.GetStateUnchecked().Releasing) {
                World.Dispatcher.Dispatch(target, new Aggregation<TId>.EntityAdded(member));
            }
        });
    }

    internal bool ShouldNotifyRemoval(KeyIndex<TId>.Binding binding)
        => _pendingAdditions?.Contains(binding.Revision) != true
            && (binding.Group!.Count == 0 || Observes<Aggregation<TId>.EntityRemoved>(binding.Group.Projection));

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

    private Entity CreateProjection(Entity member, KeyIndex<TId>.Binding binding)
    {
        var group = binding.Group!;
        var registration = _subscription;
        var created = CreateAggregationEntity(new Aggregation<TId>(group));
        if (_subscription != registration || !_index!.IsCurrent(member, binding.Revision)) return default;
        if (created.IsValid) {
            if (group.Projection == default) BindProjection(created);
            else if (created != group.Projection) created.Destroy();
        }
        return group.Projection;
    }

    internal void Changed(Entity member, Entity previous, long revision, KeyIndex<TId>.Binding binding)
    {
        if (_pendingAdditions?.Contains(revision) == true) previous = default;
        var result = Outcome<Exception>.Success;
        IndexChange addition = default;
        try {
            addition = Added(member, binding);
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        if (previous != default && _projections.ContainsKey(previous)) {
            result = result.Attempt((owner: this, member, previous),
                static (in item) => item.owner.NotifyRemoved(item.member, item.previous));
        }
        if (addition.Group.IsValid) {
            result = result.Attempt((member, addition), static (in item) => item.addition.Publish(item.member));
        }
        result.ThrowIfFailed();
    }

    private void NotifyRemoved(Entity member, Entity projection)
    {
        if (!_projections.TryGetValue(projection, out var group)) return;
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
        if (World.Dispatcher.IsSending) RetireAfterSend(this, entity);
        else entity.Destroy();

        static void RetireAfterSend(AggregatorBase<TId> owner, Entity pending)
            => owner.World.Dispatcher.RunAfterSend(() => owner.RetireEmptyGroup(pending));
    }
}

public class Aggregator<TId> : AggregatorBase<TId> where TId : notnull
{
    protected override Entity CreateAggregationEntity(in Aggregation<TId> aggregation)
        => World.Create(HList.From(aggregation));
}

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

internal sealed class KeyIndex<TId> where TId : notnull
{
    private static readonly ConditionalWeakTable<World, KeyIndex<TId>> Tables = new();

    public readonly record struct Binding(KeyGroup<TId> Group, long Revision);

    public readonly record struct Entry(KeyGroup<TId> Group, Entity Single = default)
    {
        public Entity Unique => Single != default ? Single : Group.Count == 1 ? Group.First : default;
    }

    private readonly Dictionary<Entity, Binding> _keys = [];
    private readonly Stack<KeyGroup<TId>> _spare = new();
    private readonly Func<Entity, Entity, bool> _commitRemoval;
    private QuerySubscription? _subscription;
    private int _leases;
    private long _revision;
    private UniqueWrite? _write;

    public readonly Dictionary<TId, Entry> Groups = [];
    public AggregatorBase<TId>? Aggregator;
    public int SingleCount { get; private set; }

    private KeyIndex() => _commitRemoval = CommitRemoval;

    public static KeyIndex<TId> Acquire(World world)
    {
        var index = Tables.GetValue(world, static _ => new());
        if (index._leases != 0) {
            if (index._subscription == null) throw new InvalidOperationException("The key index is being initialized.");
            index._leases++;
            return index;
        }
        index._leases = 1;
        world.ComponentIndex<Sid<TId>>() += index.Change;
        try {
            index._subscription = QuerySubscription.Index(world.Query<TypeUnion<Sid<TId>>>(), new Entries(index));
            return index;
        }
        catch {
            world.ComponentIndex<Sid<TId>>() -= index.Change;
            Tables.Remove(world);
            throw;
        }
    }

    public void Release(World world)
    {
        if (--_leases != 0) return;
        Tables.Remove(world);
        world.ComponentIndex<Sid<TId>>() -= Change;
        var subscription = _subscription!;
        _subscription = null;
        var result = Outcome<Exception>.Success.Attempt(subscription.Dispose);
        if (!world.IsDisposed) {
            foreach (var (member, binding) in _keys) {
                if (!member.IsValid) continue;
                try {
                    ref var sid = ref member.GetOrNullRef<Sid<TId>>();
                    if (!Unsafe.IsNullRef(ref sid)) sid.RestoreKey(binding.Group.Id);
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
        }
        foreach (var entry in Groups.Values) entry.Group.Clear();
        Groups.Clear();
        _keys.Clear();
        SingleCount = 0;
        result.ThrowIfFailed();
    }

    public static bool TryRead(Entity member, [MaybeNullWhen(false)] out TId id)
    {
        if (member.Host?.World is { } world && Tables.TryGetValue(world, out var index)) {
            return index.TryGetKey(member, out id);
        }
        id = default;
        return false;
    }

    public bool TryGetKey(Entity member, [MaybeNullWhen(false)] out TId id)
    {
        if (_keys.TryGetValue(member, out var binding)) {
            id = binding.Group.Id;
            return true;
        }
        id = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetSingle(in TId id, out Entity member)
    {
        member = Groups.TryGetValue(id, out var entry) ? entry.Unique : default;
        return member != default;
    }

    public bool IsCurrent(Entity member, long revision)
        => _keys.TryGetValue(member, out var binding) && binding.Revision == revision;

    private sealed class UniqueWrite(Entity member, KeyGroup<TId> target)
    {
        public readonly Entity Member = member;
        public readonly KeyGroup<TId> Target = target;
        public bool? Accepted;
    }

    public bool TryAssignUnique(Entity member, in TId id)
    {
        var world = member.Host.World!;
        var previous = _write;
        if (previous is { Accepted: null } && previous.Member == member) return false;
        var revision = _keys.GetValueOrDefault(member).Revision;
        var target = GetGroup(id);
        if (_subscription == null || !member.IsValid || _keys.GetValueOrDefault(member).Revision != revision) {
            Retire(target);
            return false;
        }
        if (target.Count != 0) return target.Count == 1 && target.First == member;

        var write = _write = new(member, target);
        target.Reservations++;
        _leases++;
        var result = Outcome<Exception>.Success;
        try {
            if (member.Contains<Sid<TId>>()) member.SetSid(id);
            else member.Add(Sid.From(id));
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        _write = previous;
        target.Reservations--;
        if (write.Accepted == false && member.IsValid && !_keys.ContainsKey(member) && member.Contains<Sid<TId>>()) {
            result = result.Attempt(member, static (in row) => row.Remove<Sid<TId>>());
        }
        result.Attempt((index: this, target), static (in item) => item.index.Retire(item.target))
            .Attempt((index: this, world), static (in item) => item.index.Release(item.world))
            .ThrowIfFailed();
        return write.Accepted == true;
    }

    public KeyValuePair<Entity, Binding>[] Snapshot() => [.. _keys];

    public KeyGroup<TId> GetGroup(in TId id, Entity joining = default)
    {
        Entry entry;
        long revision;
        do {
            revision = _revision;
            Groups.TryGetValue(id, out entry);
        } while (!typeof(TId).IsPrimitive && revision != _revision);
        if (entry.Group != null) {
            if (entry.Single != default && entry.Single != joining) Groups[id] = new(entry.Group);
            return entry.Group;
        }
        return CreateGroup(id, joining);
    }

    private KeyGroup<TId> CreateGroup(in TId id, Entity joining)
    {
        if (!_spare.TryPop(out var group)) group = new();
        group.Id = id;
        var single = Aggregator == null && typeof(TId).IsPrimitive ? joining : default;
        if (!Groups.TryAdd(id, new(group, single))) {
            group.Id = default!;
            _spare.Push(group);
            return Groups[id].Group;
        }
        return group;
    }

    public void Retire(KeyGroup<TId> group)
    {
        if (group.Count != 0 || group.Projection != default || group.Reservations != 0) return;
        Groups.Remove(group.Id);
        if (!typeof(TId).IsPrimitive && (group.Count != 0 || group.Projection != default)) {
            Groups.Add(group.Id, new(group));
            return;
        }
        _revision++;
        group.Clear();
        _spare.Push(group);
    }

    private readonly struct Entries(KeyIndex<TId> owner) : IEntityIndex
    {
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
        {
            if (entity.GetStateUnchecked().Releasing) {
                owner.WaitForRelease(entity);
                return default;
            }
            return owner.Register(entity);
        }

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            if (defer) {
                return owner._keys.TryGetValue(entity, out var prepared)
                    ? new(prepared.Group.Projection, owner.Aggregator?.Removed, owner._commitRemoval) : default;
            }
            if (!owner._keys.Remove(entity, out var binding)) return default;
            var projection = binding.Group.Projection;
            return owner.CompleteRemoval(entity, binding, projection)
                ? new(projection, owner.Aggregator!.Removed) : default;
        }
    }

    private void WaitForRelease(Entity entity)
    {
        ((IWorldEntityHost)entity.Host).AfterRelease(entity, () => {
            if (_subscription != null && entity.IsValid && entity.Contains<Sid<TId>>()) Register(entity).Publish(entity);
        });
    }

    private IndexChange Register(Entity entity)
    {
        var group = Destination(entity, entity.Get<Sid<TId>>().Value);
        if (group == null) return default;
        var binding = new Binding(group, ++_revision);
        if (!_keys.TryAdd(entity, binding)) {
            Retire(group);
            return default;
        }
        Join(entity, group);
        return Aggregator == null ? default : Aggregator.Added(entity, binding);
    }

    private KeyGroup<TId>? Destination(Entity member, in TId id)
    {
        if (_write is not { Accepted: null } write || write.Member != member) return GetGroup(id, member);
        write.Accepted = write.Target.Count == 0;
        return write.Accepted.Value ? write.Target : null;
    }

    private void Join(Entity member, KeyGroup<TId> group)
    {
        group.Add(member);
        SingleCount += group.Count switch { 1 => 1, 2 => -1, _ => 0 };
    }

    private void Leave(Entity member, KeyGroup<TId> group)
    {
        group.Remove(member);
        SingleCount += group.Count switch { 0 => -1, 1 => 1, _ => 0 };
        if (group.Count == 0 && group.Projection == default) Retire(group);
    }

    private bool CommitRemoval(Entity member, Entity projection)
        => _keys.Remove(member, out var binding) && CompleteRemoval(member, binding, projection);

    private bool CompleteRemoval(Entity member, Binding binding, Entity projection)
    {
        var group = binding.Group;
        Leave(member, group);
        return projection != default && group.Projection == projection && Aggregator != null
            && !Aggregator.IsPending(binding.Revision)
            && (group.Count == 0 || Aggregator.Observes<Aggregation<TId>.EntityRemoved>(projection));
    }

    private void Change(Entity entity, Sid<TId> previous, Sid<TId> current)
    {
        if (!_keys.TryGetValue(entity, out var prior)) {
            if (_write is { Accepted: false } failed && failed.Member == entity) Register(entity).Publish(entity);
            return;
        }
        var old = prior.Group;
        var oldId = old.Id;
        if (typeof(TId).IsPrimitive && Aggregator == null && _write == null && old.IsPrivateSingleton
            && Groups.TryAdd(current.Value, new(old, entity))) {
            Groups.Remove(oldId);
            old.Id = current.Value;
            return;
        }
        var previousProjection = old.Projection;
        Binding binding;
        try {
            var next = Destination(entity, current.Value);
            if (next == null) {
                entity.Get<Sid<TId>>().RestoreKey(oldId);
                return;
            }
            if (next == old) return;
            if (!typeof(TId).IsPrimitive && !IsCurrent(entity, prior.Revision)) {
                Retire(next);
                return;
            }
            Join(entity, next);
            binding = _keys[entity] = new(next, ++_revision);
        }
        catch {
            if (IsCurrent(entity, prior.Revision)) entity.Get<Sid<TId>>().RestoreKey(oldId);
            throw;
        }
        Leave(entity, old);
        if (Aggregator is { } owner) {
            owner.Changed(entity, owner.IsPending(prior.Revision) ? default : previousProjection, binding);
        }
    }
}

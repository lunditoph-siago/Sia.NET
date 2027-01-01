using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia.Reactors;

internal sealed class KeyIndex<TId> where TId : notnull
{
    private static readonly ConditionalWeakTable<World, KeyIndex<TId>> Tables = new();

    public readonly record struct Binding(TId Id, KeyGroup<TId>? Group = null, long Revision = 0);

    private readonly Dictionary<Entity, Binding> _keys = [];
    private readonly Stack<KeyGroup<TId>> _spare = new();
    private readonly Func<Entity, Entity, bool> _commitRemoval;
    private QuerySubscription? _subscription;
    private int _leases;
    private int _singleGroups;
    private long _revision;
    private UniqueWrite? _write;

    public readonly Dictionary<TId, Entity> Singles = [];
    public readonly Dictionary<TId, KeyGroup<TId>> Groups = [];
    public AggregatorBase<TId>? Aggregator;
    public int SingleCount => Singles.Count + _singleGroups;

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
                    if (!Unsafe.IsNullRef(ref sid)) sid.RestoreKey(binding.Id);
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
        }
        foreach (var group in Groups.Values) group.Clear();
        Singles.Clear();
        Groups.Clear();
        _keys.Clear();
        _singleGroups = 0;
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
            id = binding.Id;
            return true;
        }
        id = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetSingle(in TId id, out Entity member)
    {
        if (typeof(TId).IsPrimitive && Singles.TryGetValue(id, out member)) return true;
        if (FindGroup(id) is { Count: 1 } group) {
            member = group.First;
            return true;
        }
        member = default;
        return false;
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

    public void Attach(AggregatorBase<TId> owner)
    {
        if (Aggregator != null) throw new InvalidOperationException("This world already has an aggregator for this key.");
        if (Singles.Count != 0) {
            foreach (var id in Singles.Keys) GetGroup(id);
            Singles.TrimExcess();
        }
        Aggregator = owner;
    }

    public KeyGroup<TId>? FindGroup(in TId id)
    {
        while (true) {
            var revision = _revision;
            Groups.TryGetValue(id, out var group);
            if (typeof(TId).IsPrimitive || revision == _revision) return group;
        }
    }

    public KeyGroup<TId> GetGroup(in TId id)
    {
        KeyGroup<TId> group;
        while (true) {
            if (FindGroup(id) is { } existing) return existing;
            group = _spare.TryPop(out var spare) ? spare : new();
            group.Id = id;
            if (Groups.TryAdd(id, group)) break;
            group.Id = default!;
            _spare.Push(group);
        }
        if (typeof(TId).IsPrimitive && Singles.Remove(id, out var member)) {
            Join(member, group);
            _keys[member] = new(id, group, ++_revision);
        }
        return group;
    }

    public void Retire(KeyGroup<TId> group)
    {
        if (_leases == 0 || group.Count != 0 || group.Projection != default || group.Reservations != 0) return;
        if (typeof(TId).IsPrimitive) {
            Groups.Remove(group.Id);
        }
        else {
            group.Reservations++;
            try {
                if (!Groups.Remove(group.Id)) return;
                if (group.Count != 0 || group.Projection != default) {
                    Groups.Add(group.Id, group);
                    return;
                }
            }
            finally {
                group.Reservations--;
            }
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
                if (owner.Aggregator == null) return new(default, null, owner._commitRemoval);
                return owner._keys.TryGetValue(entity, out var prepared)
                    ? new(prepared.Group!.Projection, owner.Aggregator.Removed, owner._commitRemoval) : default;
            }
            if (!owner._keys.Remove(entity, out var binding)) return default;
            var projection = binding.Group?.Projection ?? default;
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
        var id = entity.Get<Sid<TId>>().Value;
        if (TryAddSingle(id, entity)) {
            if (!_keys.TryAdd(entity, new(id))) Singles.Remove(id);
            return default;
        }

        while (true) {
            var revision = _revision;
            var group = Destination(entity, id);
            if (group == null || _leases == 0) return default;
            if (!typeof(TId).IsPrimitive && (revision != _revision || !entity.IsValid
                || !entity.ContainsUnchecked<Sid<TId>>())) {
                Retire(group);
                if (_leases == 0 || !entity.IsValid || !entity.ContainsUnchecked<Sid<TId>>() || _keys.ContainsKey(entity)) return default;
                id = entity.Get<Sid<TId>>().Value;
                continue;
            }
            var binding = new Binding(group.Id, group, ++_revision);
            if (!_keys.TryAdd(entity, binding)) {
                Retire(group);
                return default;
            }
            Join(entity, group);
            return Aggregator == null ? default : Aggregator.Added(entity, binding);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAddSingle(in TId id, Entity member)
        => typeof(TId).IsPrimitive && Aggregator == null && _write == null
            && (Groups.Count == 0 || !Groups.ContainsKey(id)) && Singles.TryAdd(id, member);

    private KeyGroup<TId>? Destination(Entity member, in TId id)
    {
        if (_write is not { Accepted: null } write || write.Member != member) return GetGroup(id);
        write.Accepted = write.Target.Count == 0;
        return write.Accepted.Value ? write.Target : null;
    }

    private void Join(Entity member, KeyGroup<TId> group)
    {
        group.Add(member);
        _singleGroups += group.Count switch { 1 => 1, 2 => -1, _ => 0 };
    }

    private void Leave(Entity member, Binding binding)
    {
        if (binding.Group is not { } group) {
            Singles.Remove(binding.Id);
            return;
        }
        group.Remove(member);
        _singleGroups += group.Count switch { 0 => -1, 1 => 1, _ => 0 };
        if (group.Count == 0 && group.Projection == default) Retire(group);
    }

    private bool CommitRemoval(Entity member, Entity projection)
        => _keys.Remove(member, out var binding) && CompleteRemoval(member, binding, projection);

    private bool CompleteRemoval(Entity member, Binding binding, Entity projection)
    {
        Leave(member, binding);
        return projection != default && binding.Group!.Projection == projection && Aggregator?.ShouldNotifyRemoval(binding) == true;
    }

    private void Change(Entity entity, Sid<TId> previous, Sid<TId> current)
    {
        ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(_keys, entity);
        if (Unsafe.IsNullRef(ref entry)) {
            _revision++;
            if (_write is { Accepted: false } failed && failed.Member == entity) Register(entity).Publish(entity);
            return;
        }
        var prior = entry;
        var oldId = prior.Id;
        if (typeof(TId).IsPrimitive && EqualityComparer<TId>.Default.Equals(oldId, current.Value)) return;
        if (TryAddSingle(current.Value, entity)) {
            entry = new(current.Value);
            Leave(entity, prior);
            return;
        }
        var previousProjection = prior.Group?.Projection ?? default;
        Binding binding;
        try {
            var next = Destination(entity, current.Value);
            if (next == null) {
                entity.Get<Sid<TId>>().RestoreKey(oldId);
                return;
            }
            if (next == prior.Group) return;
            if (!typeof(TId).IsPrimitive && !IsCurrent(entity, prior.Revision)) {
                Retire(next);
                return;
            }
            Join(entity, next);
            binding = _keys[entity] = new(next.Id, next, ++_revision);
        }
        catch {
            if (IsCurrent(entity, prior.Revision)) entity.Get<Sid<TId>>().RestoreKey(oldId);
            throw;
        }
        Leave(entity, prior);
        Aggregator?.Changed(entity, previousProjection, prior.Revision, binding);
    }
}

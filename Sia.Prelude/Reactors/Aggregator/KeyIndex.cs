using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia.Reactors;

internal sealed class KeyIndex<TId> where TId : notnull
{
    private static readonly ConditionalWeakTable<World, KeyIndex<TId>> Tables = new();

    public record struct Binding(TId Id, KeyGroup<TId>? Group = null, long Revision = 0);

    private readonly Dictionary<Entity, Binding> _keys = [];
    private readonly Stack<KeyGroup<TId>> _spare = new();
    private readonly Func<Entity, Entity, IndexChange> _commitRemoval;
    private QuerySubscription? _subscription;
    private int _leases;
    private int _singleGroups;
    private long _revision;
    private UniqueWrite? _write;

    private struct Slot
    {
        public Entity Member;
        public TId Id;
        public int Overflow;
    }

    private Slot[] _slots = [];
    private readonly Dictionary<TId, Entity> _collisions = [];
    private int _occupied;
    private int _shift;

    public IEnumerable<KeyValuePair<TId, Entity>> Singles {
        get {
            foreach (var (member, binding) in _keys) {
                if (binding.Group == null) yield return new(binding.Id, member);
            }
        }
    }

    public readonly Dictionary<TId, KeyGroup<TId>> Groups = [];
    public AggregatorBase<TId>? Aggregator;
    public int SingleCount => _occupied + _collisions.Count + _singleGroups;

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
        _slots = [];
        _occupied = 0;
        _collisions.Clear();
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
        if (typeof(TId).IsPrimitive && _slots.Length != 0) {
            ref readonly var slot = ref _slots[SlotIndex(id, _slots.Length)];
            if (slot.Member != default && EqualityComparer<TId>.Default.Equals(slot.Id, id)) {
                member = slot.Member;
                return true;
            }
            if (slot.Overflow != 0 && _collisions.TryGetValue(id, out member)) return true;
        }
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
        foreach (var slot in _slots) {
            if (slot.Member != default) GetGroup(slot.Id);
        }
        foreach (var id in _collisions.Keys) GetGroup(id);
        _slots = [];
        _shift = 0;
        _collisions.TrimExcess();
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
        if (typeof(TId).IsPrimitive && _slots.Length == 0) {
            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(Groups, id, out var exists);
            if (exists) return entry!;
            entry = _spare.TryPop(out var pooled) ? pooled : new();
            entry.Id = id;
            return entry;
        }

        KeyGroup<TId> group;
        while (true) {
            if (FindGroup(id) is { } existing) return existing;
            group = _spare.TryPop(out var spare) ? spare : new();
            group.Id = id;
            if (Groups.TryAdd(id, group)) break;
            group.Id = default!;
            _spare.Push(group);
        }
        if (typeof(TId).IsPrimitive && RemoveSingle(id, out var member)) {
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
        public IndexChange Add(Entity entity, IReactiveEntityHost? source, bool defer)
        {
            if (entity.GetStateUnchecked().Releasing) {
                owner.WaitForRelease(entity);
                return default;
            }
            return owner.Register(entity, defer);
        }

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            if (defer) {
                if (owner.Aggregator == null) return new(default, null, owner._commitRemoval);
                return owner._keys.TryGetValue(entity, out var prepared)
                    ? new(prepared.Group!.Projection, null, owner._commitRemoval) : default;
            }
            if (!owner._keys.Remove(entity, out var binding)) return default;
            var projection = binding.Group?.Projection ?? default;
            return owner.CompleteRemoval(entity, binding, projection);
        }
    }

    private void WaitForRelease(Entity entity)
    {
        ((IWorldEntityHost)entity.Host).AfterRelease(entity, () => {
            if (_subscription != null && entity.IsValid && entity.Contains<Sid<TId>>()) Register(entity).Publish(entity);
        });
    }

    private IndexChange Register(Entity entity, bool defer = false)
    {
        var id = entity.Get<Sid<TId>>().Value;
        if (TryAddSingle(id, entity)) {
            if (!_keys.TryAdd(entity, new(id))) RemoveSingle(id, out _);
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
            return Aggregator == null ? default : Aggregator.Added(entity, binding, defer);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAddSingle(in TId id, Entity member, bool changing = false, TId previousId = default!)
    {
        if (!typeof(TId).IsPrimitive || Aggregator != null || _write != null
            || Groups.Count != 0 && Groups.ContainsKey(id)) return false;
        if (!changing && _slots.Length <= _occupied + 2 * _collisions.Count) Grow();
        ref var slot = ref _slots[SlotIndex(id, _slots.Length)];
        if (changing && slot.Member == member) {
            if (slot.Overflow != 0 && _collisions.ContainsKey(id)) return false;
            slot.Id = id;
            return true;
        }
        if (slot.Member == default) {
            if (slot.Overflow != 0 && _collisions.ContainsKey(id)) return false;
            slot.Id = id;
            slot.Member = member;
            _occupied++;
        }
        else {
            if (EqualityComparer<TId>.Default.Equals(slot.Id, id) || !_collisions.TryAdd(id, member)) return false;
            slot.Overflow++;
        }
        if (changing) RemoveSingle(previousId, out _);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int SlotIndex(TId id, int capacity)
        => (int)BitOperations.RotateRight((uint)id.GetHashCode(), _shift) & (capacity - 1);

    private void Grow()
    {
        if (_shift == 0 && _collisions.Count > _occupied) {
            var bits = 0;
            foreach (var slot in _slots) {
                if (slot.Member != default) bits |= slot.Id.GetHashCode();
            }
            foreach (var id in _collisions.Keys) bits |= id.GetHashCode();
            _shift = BitOperations.TrailingZeroCount(bits);
        }
        var next = new Slot[Math.Max(8, _slots.Length * 2)];
        foreach (var entry in _slots) {
            if (entry.Member == default) continue;
            next[SlotIndex(entry.Id, next.Length)] = new() { Id = entry.Id, Member = entry.Member };
        }
        foreach (var (id, member) in _collisions) {
            ref var slot = ref next[SlotIndex(id, next.Length)];
            if (slot.Member != default) {
                slot.Overflow++;
                continue;
            }
            slot.Id = id;
            slot.Member = member;
            _collisions.Remove(id);
            _occupied++;
        }
        _slots = next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool RemoveSingle(TId id, out Entity member)
    {
        if (_slots.Length != 0) {
            ref var slot = ref _slots[SlotIndex(id, _slots.Length)];
            if (slot.Member != default && EqualityComparer<TId>.Default.Equals(slot.Id, id)) {
                member = slot.Member;
                slot.Id = default!;
                slot.Member = default;
                _occupied--;
                return true;
            }
            if (slot.Overflow != 0 && _collisions.Remove(id, out member)) {
                slot.Overflow--;
                return true;
            }
        }
        member = default;
        return false;
    }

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
            RemoveSingle(binding.Id, out _);
            return;
        }
        group.Remove(member);
        _singleGroups += group.Count switch { 0 => -1, 1 => 1, _ => 0 };
        if (group.Count == 0 && group.Projection == default) Retire(group);
    }

    private IndexChange CommitRemoval(Entity member, Entity projection)
        => _keys.Remove(member, out var binding) ? CompleteRemoval(member, binding, projection) : default;

    private IndexChange CompleteRemoval(Entity member, Binding binding, Entity projection)
    {
        Leave(member, binding);
        return projection != default && binding.Group!.Projection == projection && Aggregator is { } aggregator
            ? aggregator.Removal(binding, projection) : default;
    }

    private void Change(Entity entity, Sid<TId> previous, Sid<TId> current)
    {
        ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(_keys, entity);
        if (Unsafe.IsNullRef(ref entry)) {
            _revision++;
            if (_write is { Accepted: false } failed && failed.Member == entity) Register(entity).Publish(entity);
            return;
        }
        if (typeof(TId).IsPrimitive && EqualityComparer<TId>.Default.Equals(entry.Id, current.Value)) return;
        if (TryAddSingle(current.Value, entity, entry.Group == null, entry.Id)) {
            if (entry.Group == null) {
                entry.Id = current.Value;
            }
            else {
                Leave(entity, entry);
                entry = new(current.Value);
            }
            return;
        }
        ChangeGroup(entity, entry, current.Value);
    }

    private void ChangeGroup(Entity entity, Binding prior, TId id)
    {
        var previousProjection = prior.Group?.Projection ?? default;
        Binding binding;
        try {
            var next = Destination(entity, id);
            if (next == null) {
                entity.Get<Sid<TId>>().RestoreKey(prior.Id);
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
            if (IsCurrent(entity, prior.Revision)) entity.Get<Sid<TId>>().RestoreKey(prior.Id);
            throw;
        }
        Leave(entity, prior);
        Aggregator?.Changed(entity, previousProjection, prior.Revision, binding);
    }
}

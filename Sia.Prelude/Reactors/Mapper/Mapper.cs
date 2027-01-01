using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia.Reactors;

public class Mapper<TId> : ReactorBase, IReadOnlyDictionary<TId, Entity>
    where TId : notnull
{
    private KeyIndex<TId>? _index;

    public IEnumerable<TId> Keys => this.Select(static entry => entry.Key);
    public IEnumerable<Entity> Values => this.Select(static entry => entry.Value);
    public int Count => _index?.SingleCount ?? 0;

    public Entity this[TId key] {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get {
            var index = _index ?? throw new KeyNotFoundException();
            if (typeof(TId).IsPrimitive) {
                ref var member = ref CollectionsMarshal.GetValueRefOrNullRef(index.Singles, key);
                if (!Unsafe.IsNullRef(ref member)) return member;
            }
            return index.FindGroup(key) is { Count: 1 } group ? group.First : throw new KeyNotFoundException();
        }
    }

    public override void OnInitialize(World world)
    {
        base.OnInitialize(world);
        try {
            _index = KeyIndex<TId>.Acquire(world);
        }
        catch {
            base.OnUninitialize(world);
            throw;
        }
    }

    public override void OnUninitialize(World world)
    {
        if (!IsAttachedTo(world)) throw new InvalidOperationException("The reactor is not registered with this world.");
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        var index = _index;
        _index = null;
        try {
            index?.Release(world);
        }
        finally {
            base.OnUninitialize(world);
        }
    }

    public bool ContainsKey(TId key) => TryGetValue(key, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(TId key, [MaybeNullWhen(false)] out Entity value)
    {
        if (_index != null) return _index.TryGetSingle(key, out value);
        value = default;
        return false;
    }

    public IEnumerator<KeyValuePair<TId, Entity>> GetEnumerator()
    {
        if (_index is not { } index) yield break;
        foreach (var pair in index.Singles) yield return pair;
        foreach (var (id, group) in index.Groups) {
            if (group.Count == 1) yield return new(id, group.First);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

using System.Buffers;
using System.Runtime.CompilerServices;

namespace Sia;

internal interface IIndexedEntityHost
{
    void AttachIndex(IEntityIndex index);
    void DetachIndex(IEntityIndex index);
}

internal interface IEntityIndex
{
    IndexChange Add(Entity entity, IReactiveEntityHost? source);
    IndexChange Remove(Entity entity, IReactiveEntityHost? destination);
}

internal readonly record struct IndexChange(
    Entity Group, Action<Entity, Entity>? Notify, Func<Entity, Entity, bool>? Commit = null)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Publish(Entity entity)
    {
        if (Commit is null || Commit(entity, Group)) Notify?.Invoke(entity, Group);
    }
}

internal struct IndexChanges : IDisposable
{
    private IndexChange _first;
    private IndexChange[]? _buffer;
    private int _count;

    public readonly bool IsEmpty => _count == 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Prepare(Entity entity, IReactiveEntityHost destination, IEntityIndex[] indexes)
    {
        _first = indexes[0].Remove(entity, destination);
        if (_first.Notify is not null || _first.Commit is not null) _count = 1;
        if (indexes.Length > 1) PrepareRemaining(entity, destination, indexes);
    }

    private void PrepareRemaining(Entity entity, IReactiveEntityHost destination, IEntityIndex[] indexes)
    {
        for (var i = 1; i < indexes.Length; i++) {
            var change = indexes[i].Remove(entity, destination);
            if (change.Commit is null && change.Notify is null) continue;
            if (_count == 0) _first = change;
            else {
                _buffer ??= ArrayPool<IndexChange>.Shared.Rent(indexes.Length);
                _buffer[_count] = change;
            }
            _count++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void Publish(Entity entity, IEntityIndex[] indexes, IReactiveEntityHost? source = null)
    {
        if (_count == 0 && indexes.Length == 1) {
            indexes[0].Add(entity, source).Publish(entity);
        }
        else if (_count == 1 && indexes.Length == 0) {
            _first.Publish(entity);
        }
        else if (_count + indexes.Length > 1) {
            PublishMany(entity, indexes, static (index, member, from) => index.Add(member, from), source);
        }
    }

    public readonly void PublishMany(Entity entity, IEntityIndex[] indexes,
        Func<IEntityIndex, Entity, IReactiveEntityHost?, IndexChange> update, IReactiveEntityHost? source = null)
    {
        var length = _count + indexes.Length;
        var changes = _buffer is not null && _buffer.Length >= length
            ? _buffer : ArrayPool<IndexChange>.Shared.Rent(length);
        try {
            if (_count > 0) changes[0] = _first;
            if (_count > 1 && changes != _buffer) _buffer.AsSpan(1, _count - 1).CopyTo(changes.AsSpan(1));

            var result = Outcome<Exception>.Success;
            var written = 0;
            for (var i = 0; i < length; i++) {
                try {
                    var change = i < _count ? changes[i] : update(indexes[i - _count], entity, source);
                    if ((change.Commit is null || change.Commit(entity, change.Group)) && change.Notify is not null) {
                        changes[written++] = change;
                    }
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }

            foreach (var change in changes.AsSpan(0, written)) {
                if (change.Group.IsValid) {
                    result = result.Attempt((entity, change), static (in item) =>
                        item.change.Notify!(item.entity, item.change.Group));
                }
            }
            result.ThrowIfFailed();
        }
        finally {
            if (changes != _buffer) ArrayPool<IndexChange>.Shared.Return(changes, clearArray: true);
        }
    }

    public void Dispose()
    {
        if (_buffer is not null) ArrayPool<IndexChange>.Shared.Return(_buffer, clearArray: true);
    }
}

public partial class World
{
    // Only the split MoveOut/MoveIn API needs to carry changes across calls.
    private Dictionary<Entity, IndexChanges>? _pendingIndexes;

    internal void StageIndexes(Entity entity, IndexChanges changes)
        => (_pendingIndexes ??= []).Add(entity, changes);

    internal IndexChanges TakeIndexes(Entity entity)
        => _pendingIndexes is not null && _pendingIndexes.Remove(entity, out var changes) ? changes : default;
}

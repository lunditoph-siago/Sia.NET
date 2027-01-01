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
    IndexChange Add(Entity entity, IReactiveEntityHost? source, bool defer);
    IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer);
}

internal readonly record struct IndexChange(
    Entity Group, Action<Entity, Entity>? Notify, Func<Entity, Entity, IndexChange>? Commit = null)
{
    public IndexChange Apply(Entity entity) => Commit is null ? this : Commit(entity, Group);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Publish(Entity entity)
    {
        if (Commit == null) {
            Notify?.Invoke(entity, Group);
            return;
        }
        var change = Commit(entity, Group);
        change.Notify?.Invoke(entity, change.Group);
    }
}

internal struct IndexChanges : IDisposable
{
    public interface IOperation
    {
        static abstract IndexChange Apply(IEntityIndex index, Entity entity, IReactiveEntityHost? source, bool defer);
    }

    public readonly struct Add : IOperation
    {
        public static IndexChange Apply(IEntityIndex index, Entity entity, IReactiveEntityHost? source, bool defer)
            => index.Add(entity, source, defer);
    }

    public readonly struct Release : IOperation
    {
        public static IndexChange Apply(IEntityIndex index, Entity entity, IReactiveEntityHost? source, bool defer)
            => index.Remove(entity, null, defer: false);
    }

    private const int InlineCapacity = 2;

    [InlineArray(InlineCapacity)]
    private struct InlineChanges
    {
        private IndexChange _first;
    }

    private InlineChanges _inline;
    private IndexChange[]? _buffer;
    private int _count;

    private EntityMigrationHandler? _moveOutObservers;
    private int _notifiedCount;

    public readonly bool IsEmpty => _count == 0 && _moveOutObservers is null;

    public void NotifyMoveOut(Entity entity, IReactiveEntityHost destination,
        EntityMigrationHandler snapshot, scoped ref EntityMigrationHandler? subscriptions)
    {
        _moveOutObservers = snapshot;
        if (snapshot.HasSingleTarget) {
            _notifiedCount = 1;
            snapshot(entity, destination);
        }
        else {
            foreach (var observer in Delegate.EnumerateInvocationList(snapshot)) {
                _notifiedCount++;
                observer(entity, destination);
            }
        }

        while (Volatile.Read(ref subscriptions) is { } current && !ReferenceEquals(current, snapshot)) {
            snapshot = current;
            foreach (var observer in Delegate.EnumerateInvocationList(current)) {
                if (observer.Target is not IEntityRemovalObserver || WasNotified(observer)) continue;
                _moveOutObservers += observer;
                _notifiedCount++;
                observer(entity, destination);
            }
        }
    }

    private readonly bool WasNotified(EntityMigrationHandler target)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(_moveOutObservers)) {
            if (observer == target) return true;
        }
        return false;
    }

    public readonly void RestoreMove(Entity entity, IEntityHost destination, Exception error)
    {
        if (_moveOutObservers is null) return;
        var target = (IReactiveEntityHost)WorldHostUtils.ResolveOwner(destination);
        var result = WorldEntityOwner.RestoreMembership(_moveOutObservers, entity, target,
            Outcome<Exception>.Success, _notifiedCount);
        if (!result.IsSuccess) Outcome<Exception>.Failure(error).Combine(result).ThrowFailure();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Prepare(Entity entity, IReactiveEntityHost? destination, scoped ReadOnlySpan<IEntityIndex> indexes)
    {
        foreach (var index in indexes) {
            var change = index.Remove(entity, destination, defer: true);
            if (change.Commit is null && change.Notify is null) continue;
            if (_count < InlineCapacity) {
                _inline[_count++] = change;
                continue;
            }
            AppendOverflow(change, indexes.Length);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AppendOverflow(in IndexChange change, int capacity)
    {
        if (_buffer is null) {
            _buffer = ArrayPool<IndexChange>.Shared.Rent(capacity);
            ((ReadOnlySpan<IndexChange>)_inline).CopyTo(_buffer);
        }
        _buffer[_count++] = change;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Publish<TOperation>(Entity entity, scoped ReadOnlySpan<IEntityIndex> indexes)
        where TOperation : struct, IOperation
    {
        if (indexes.Length == 1) {
            TOperation.Apply(indexes[0], entity, null, defer: false).Publish(entity);
        }
        else if (!indexes.IsEmpty) {
            PublishAll(entity, indexes);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void PublishAll(Entity target, scoped ReadOnlySpan<IEntityIndex> all)
            => default(IndexChanges).PublishMany<TOperation>(target, all, null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void PublishMove(Entity entity, scoped ReadOnlySpan<IEntityIndex> indexes, IReactiveEntityHost source)
    {
        if (_count == 0 && indexes.Length == 1) {
            indexes[0].Add(entity, source, defer: false).Publish(entity);
        }
        else if (_count == 1 && indexes.IsEmpty) {
            _inline[0].Publish(entity);
        }
        else if (_count + indexes.Length > 1) {
            PublishMany<Add>(entity, indexes, source);
        }
    }

    private readonly void PublishMany<TOperation>(Entity entity, scoped ReadOnlySpan<IEntityIndex> indexes, IReactiveEntityHost? source)
        where TOperation : struct, IOperation
    {
        var length = _count + indexes.Length;
        ReadOnlySpan<IndexChange> prepared = _buffer is null ? _inline : _buffer;
        InlineChanges inline = default;
        IndexChange[]? rented = null;
        Span<IndexChange> changes = length <= InlineCapacity ? inline
            : _buffer is not null && _buffer.Length >= length ? _buffer
            : rented = ArrayPool<IndexChange>.Shared.Rent(length);
        try {
            var result = Outcome<Exception>.Success;
            var written = 0;
            for (var i = 0; i < length; i++) {
                try {
                    var change = i < _count ? prepared[i].Apply(entity)
                        : TOperation.Apply(indexes[i - _count], entity, source, defer: true);
                    if (change.Commit != null || change.Notify != null) {
                        changes[written++] = change;
                    }
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }

            foreach (ref var change in changes[..written]) {
                if (change.Commit == null) continue;
                try {
                    change = change.Apply(entity);
                }
                catch (Exception error) {
                    change = default;
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }

            foreach (ref readonly var change in changes[..written]) {
                try {
                    change.Notify?.Invoke(entity, change.Group);
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
            result.ThrowIfFailed();
        }
        finally {
            if (rented is not null) ArrayPool<IndexChange>.Shared.Return(rented, clearArray: true);
        }
    }

    public void Dispose()
    {
        if (_buffer is not null) ArrayPool<IndexChange>.Shared.Return(_buffer, clearArray: true);
    }
}

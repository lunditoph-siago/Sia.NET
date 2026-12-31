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
    IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer);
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
    public interface IOperation
    {
        static abstract IndexChange Apply(IEntityIndex index, Entity entity, IReactiveEntityHost? source);
    }

    public readonly struct Add : IOperation
    {
        public static IndexChange Apply(IEntityIndex index, Entity entity, IReactiveEntityHost? source)
            => index.Add(entity, source);
    }

    public readonly struct Release : IOperation
    {
        public static IndexChange Apply(IEntityIndex index, Entity entity, IReactiveEntityHost? source)
            => index.Remove(entity, null, false);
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

    private EntityMigrationHandler? _moving;
    private int _notified;

    public readonly bool IsEmpty => _count == 0 && _moving is null;

    public void NotifyMoveOut(Entity entity, IReactiveEntityHost destination, EntityMigrationHandler observers, WorldEntityOwner owner)
    {
        _moving = observers;
        if (observers.HasSingleTarget) {
            _notified = 1;
            observers(entity, destination);
        }
        else {
            foreach (var observer in Delegate.EnumerateInvocationList(observers)) {
                _notified++;
                observer(entity, destination);
            }
        }
        while (Volatile.Read(ref owner.MovedOut) is { } current && !ReferenceEquals(current, observers)) {
            observers = current;
            foreach (var observer in Delegate.EnumerateInvocationList(current)) {
                if (observer.Target is not IEntityRemovalObserver || Contains(_moving, observer)) continue;
                _moving += observer;
                _notified++;
                observer(entity, destination);
            }
        }

        static bool Contains(EntityMigrationHandler observers, EntityMigrationHandler target)
        {
            foreach (var observer in Delegate.EnumerateInvocationList(observers)) {
                if (observer == target) return true;
            }
            return false;
        }
    }

    public readonly void RestoreMove(Entity entity, IEntityHost destination, Exception error)
    {
        if (_moving is null) return;
        var target = (IReactiveEntityHost)WorldHostUtils.ResolveOwner(destination);
        var result = WorldEntityOwner.RestoreMembership(_moving, entity, target, Outcome<Exception>.Success, _notified);
        if (!result.IsSuccess) Outcome<Exception>.Failure(error).Combine(result).ThrowFailure();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Prepare(Entity entity, IReactiveEntityHost? destination, scoped ReadOnlySpan<IEntityIndex> indexes)
    {
        foreach (var index in indexes) {
            var change = index.Remove(entity, destination, true);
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
            TOperation.Apply(indexes[0], entity, null).Publish(entity);
        }
        else if (!indexes.IsEmpty) {
            default(IndexChanges).PublishMany<TOperation>(entity, indexes, null);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void PublishMove(Entity entity, scoped ReadOnlySpan<IEntityIndex> indexes, IReactiveEntityHost source)
    {
        if (_count == 0 && indexes.Length == 1) {
            indexes[0].Add(entity, source).Publish(entity);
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
                    var change = i < _count ? prepared[i]
                        : TOperation.Apply(indexes[i - _count], entity, source);
                    if ((change.Commit is null || change.Commit(entity, change.Group)) && change.Notify is not null) {
                        changes[written++] = change;
                    }
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }

            foreach (ref readonly var change in changes[..written]) {
                try {
                    if (change.Group.IsValid) change.Notify!(entity, change.Group);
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

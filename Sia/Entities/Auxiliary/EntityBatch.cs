namespace Sia;

// A query with one exact host can move its current rows directly. A snapshot must still match in order.
internal readonly ref struct EntityBatch(IEntityHost host, int count)
{
    private readonly ReadOnlySpan<Entity> _snapshot;

    internal EntityBatch(IEntityHost host, ReadOnlySpan<Entity> snapshot) : this(host, snapshot.Length)
        => _snapshot = snapshot;

    private WorldEntityHost<TEntity, ArrayEntityHost<TEntity>>? GetSource<TEntity>()
        where TEntity : struct, IHList
    {
        if (host is not WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> { ManagedHost: { } storage } source
            || count == 0 || count != storage.Count) return null;
        var handles = storage.EntityHandles;
        if (handles.Length != count || !ReferenceEquals(handles[0].Host, source)
            || (!_snapshot.IsEmpty && !_snapshot.SequenceEqual(handles))) return null;
        source.World.EnsureOwnerThread();
        return source;
    }

    private ref struct AddBatch<TComponent>(EntityBatch rows, TComponent initial) : IGenericStructTypeHandler<IHList>
    {
        private readonly EntityBatch _rows = rows;
        public bool Applied;

        public void Handle<TEntity>() where TEntity : struct, IHList
        {
            if (_rows.GetSource<TEntity>() is not { } source
                || !source.World.TryGetHost<HList<TComponent, TEntity>, ArrayEntityHost<HList<TComponent, TEntity>>>(out var target)) return;
            Applied = source.InnerHost.TryBulkAddAll(source, target, initial);
        }
    }

    private ref struct RemoveBatch<TComponent>(EntityBatch rows) : IGenericStructTypeHandler<IHList>
    {
        private readonly EntityBatch _rows = rows;
        public bool Applied;

        public unsafe void Handle<TEntity>() where TEntity : struct, IHList
        {
            if (_rows.GetSource<TEntity>() is not { } source
                || !typeof(TEntity).IsGenericType || typeof(TEntity).GetGenericTypeDefinition() != typeof(HList<,>)
                || source.Descriptor.Components[0].Type != typeof(TComponent)) return;
            // HList.Remove calls the head handler synchronously and never retains it.
            var applied = false;
            default(TEntity).Remove(TypeProxy<TComponent>._, new RemoveHead<TComponent, TEntity>(source, &applied));
            Applied = applied;
        }
    }

    private readonly unsafe struct RemoveHead<TComponent, TEntity>(
        WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> source, bool* applied)
        : IGenericStructHandler<IHList> where TEntity : struct, IHList
    {
        public void Handle<TTail>(in TTail tail) where TTail : struct, IHList
        {
            if (source.World.TryGetHost<TTail, ArrayEntityHost<TTail>>(out var target)) {
                *applied = source.InnerHost.TryBulkRemoveHeadAll<TComponent, TTail>(source, target);
            }
        }
    }

    internal bool TryAdd<TComponent>(TComponent value)
    {
        var batch = new AddBatch<TComponent>(this, value);
        host.Descriptor.HandleType(ref batch);
        return batch.Applied;
    }

    internal bool TryRemove<TComponent>()
    {
        var batch = new RemoveBatch<TComponent>(this);
        host.Descriptor.HandleType(ref batch);
        return batch.Applied;
    }

    internal static void CopyTo(IEntityHost host, Span<Entity> destination)
    {
        var handles = host is IWorldBatchHost batch ? batch.EntityHandles : host.UnsafeGetEntitySpan();
        handles[..destination.Length].CopyTo(destination);
    }
}

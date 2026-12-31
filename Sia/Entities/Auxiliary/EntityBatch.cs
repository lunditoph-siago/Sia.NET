namespace Sia;

internal readonly ref struct EntityBatch(IEntityHost host, int count)
{
    private readonly ReadOnlySpan<Entity> _snapshot;

    public EntityBatch(IEntityHost host, ReadOnlySpan<Entity> snapshot) : this(host, snapshot.Length)
        => _snapshot = snapshot;

    private WorldEntityHost<TEntity, ArrayEntityHost<TEntity>>? GetSource<TEntity>()
        where TEntity : struct, IHList
    {
        if (host is not WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> { ManagedHost: { } storage } source
            || count == 0 || count != storage.Count) return null;
        var handles = storage.EntityHandles;
        if (handles.Length != count || !ReferenceEquals(handles[0].Host, source)
            || (!_snapshot.IsEmpty && !_snapshot.SequenceEqual(handles))) return null;
        if (!source.World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        return source;
    }

    private ref struct AddBatch<TComponent>(EntityBatch rows, TComponent initial) : IGenericStructTypeHandler<IHList>
    {
        private readonly EntityBatch _rows = rows;
        public bool Applied;

        public void Handle<TEntity>()
            where TEntity : struct, IHList
            => Applied = _rows.TryAdd<TEntity, TComponent>(initial);
    }

    private ref struct RemoveBatch<TComponent>(EntityBatch rows) : IGenericStructTypeHandler<IHList>
    {
        private readonly EntityBatch _rows = rows;
        public bool Applied;

        public void Handle<TEntity>()
            where TEntity : struct, IHList
            => Applied = _rows.TryRemove<TEntity, TComponent>();
    }

    private struct RemoveHead<TComponent, TEntity>(WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> source)
        : IGenericStructTypeHandler<IHList>
        where TEntity : struct, IHList
    {
        public bool Applied;

        public void Handle<TTail>()
            where TTail : struct, IHList
        {
            if (source.World.TryGetHost<TTail, ArrayEntityHost<TTail>>(out var target)) {
                Applied = source.TryBulkRemoveHeadAll<TComponent, TTail>(target);
            }
        }
    }

    public bool TryAdd<TComponent>(TComponent value)
    {
        var batch = new AddBatch<TComponent>(this, value);
        host.Descriptor.HandleType(ref batch);
        return batch.Applied;
    }

    public bool TryAdd<TEntity, TComponent>(in TComponent initial)
        where TEntity : struct, IHList
        => GetSource<TEntity>() is { } source
            && source.World.TryGetHost<HList<TComponent, TEntity>, ArrayEntityHost<HList<TComponent, TEntity>>>(out var target)
            && source.TryBulkAddAll(target, new BatchRows<TEntity>.AddHead<TComponent>(initial));

    public bool TryRemove<TComponent>()
    {
        var batch = new RemoveBatch<TComponent>(this);
        host.Descriptor.HandleType(ref batch);
        return batch.Applied;
    }

    public bool TryRemove<TEntity, TComponent>()
        where TEntity : struct, IHList
    {
        if (GetSource<TEntity>() is not { } source) { return false; }
        var remove = new RemoveHead<TComponent, TEntity>(source);
        TEntity.HandleTailType(TypeProxy<TComponent>._, ref remove);
        return remove.Applied;
    }

    public static void CopyTo(IEntityHost host, scoped Span<Entity> destination)
    {
        var handles = host is IEntityRowSource { FixedRows: { } rows } ? rows.Entities : host.UnsafeGetEntitySpan();
        handles[..destination.Length].CopyTo(destination);
    }
}

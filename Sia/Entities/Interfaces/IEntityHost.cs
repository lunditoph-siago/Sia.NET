namespace Sia;

public interface IEntityHost : IEnumerable<Entity>, IDisposable
{
    event Action<IEntityHost>? OnDisposed;

    Type EntityType { get; }
    EntityDescriptor Descriptor { get; }

    World? World => null;
    bool IsClosed => false;

    int Capacity { get; }
    int Count { get; }
    int Version { get; }

    void OnInitialize(World world) {}

    Entity Create();
    void Release(Entity entity);
    void MoveOut(Entity entity, IEntityHost destination);

    bool Contains(Entity entity) => Enumerable.Contains(this, entity);
    Entity GetEntity(int slot);
    ref byte GetByteRef(int slot);

    void GetHList<THandler>(int slot, in THandler handler)
        where THandler : IRefGenericHandler<IHList>;

    void Add<TComponent>(Entity entity, in TComponent initial);

    bool TryAddAll<TComponent>(ReadOnlySpan<Entity> entities, in TComponent initial) => false;

    void AddMany<TList>(Entity entity, in TList list)
        where TList : struct, IHList;
    void Set<TComponent>(Entity entity, in TComponent value);

    void Remove<TComponent>(Entity entity, out bool success);

    bool TryRemoveAll<TComponent>(ReadOnlySpan<Entity> entities) => false;

    void RemoveMany<TList>(Entity entity)
        where TList : struct, IHList;

    object Box(int slot);

    IEntityHost<UEntity> GetSiblingHost<UEntity>()
        where UEntity : struct, IHList;
    void GetSiblingHostType<UEntity, THandler>(in THandler hostTypeHandler)
        where UEntity : struct, IHList
        where THandler : IGenericConcreteTypeHandler<IEntityHost<UEntity>>;

    Span<Entity> UnsafeGetEntitySpan();

    bool TryGetSequentialBytes(out Span<byte> bytes)
    {
        bytes = default;
        return false;
    }
}

public interface IReactiveEntityHost : IEntityHost
{
    event EntityHandler? OnEntityCreated;
    event EntityHandler? OnEntityReleased;
    event EntityMigrationHandler? OnEntityMovedOut;
    event EntityMigrationHandler? OnEntityMovedIn;

    // World hosts publish to indexes before creation callbacks and remove from them after move vetoes.
    internal event EntityHandler? OnEntityPublishing {
        add => OnEntityCreated += value;
        remove => OnEntityCreated -= value;
    }

    internal event EntityMigrationHandler? OnEntityLeaving {
        add => OnEntityMovedOut += value;
        remove => OnEntityMovedOut -= value;
    }
}

public interface IEntityHost<TEntity> : IEntityHost
    where TEntity : struct, IHList
{
    Entity Create(in TEntity initial);
    void MoveIn(Entity entity, in TEntity data, IEntityHost source);
    ref TEntity GetRef(int slot);
}

namespace Sia;

public class UnmanagedArrayEntityHost<TEntity>(int initialCapacity)
    : BufferEntityHost<TEntity, UnmanagedArrayBuffer<TEntity>>(new UnmanagedArrayBuffer<TEntity>(initialCapacity))
    where TEntity : struct, IHList
{
    public UnmanagedArrayEntityHost() : this(0) {}

    public override IEntityHost<UEntity> GetSiblingHost<UEntity>()
        => World is { } world ? world.GetUnmanagedArrayHost<UEntity>() : base.GetSiblingHost<UEntity>();
}

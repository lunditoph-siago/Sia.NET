namespace Sia;

public class ArrayEntityHost<TEntity>(int initialCapacity)
    : BufferEntityHost<TEntity, ArrayBuffer<TEntity>>(new ArrayBuffer<TEntity>(initialCapacity))
    where TEntity : struct, IHList
{
    public ArrayEntityHost() : this(0) {}

    public override IEntityHost<UEntity> GetSiblingHost<UEntity>()
        => World is { } world ? world.AcquireHost<UEntity, ArrayEntityHost<UEntity>>() : base.GetSiblingHost<UEntity>();
}

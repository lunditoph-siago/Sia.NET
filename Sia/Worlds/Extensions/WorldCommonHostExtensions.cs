namespace Sia;

public static class WorldCommonHostExtensions
{
    #region ArrayHost

    public static WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> GetArrayHost<TEntity>(this World world)
        where TEntity : struct, IHList
        => world.AcquireHost<TEntity, ArrayEntityHost<TEntity>>();

    public static Entity Create(this World world)
        => world.GetArrayHost<EmptyHList>().Create();

    public static Entity Create<TEntity>(this World world, in TEntity initial)
        where TEntity : struct, IHList
        => world.TryGetHost<TEntity, ArrayEntityHost<TEntity>>(out var host)
            ? host.Create(initial) : CreateInNewHost<TEntity, ArrayEntityHost<TEntity>>(world, initial);

    #endregion // ArrayHost

    #region UnmanagedArrayHost

    public static WorldEntityHost<TEntity, UnmanagedArrayEntityHost<TEntity>> GetUnmanagedArrayHost<TEntity>(this World world)
        where TEntity : struct, IHList
        => world.AcquireHost<TEntity, UnmanagedArrayEntityHost<TEntity>>();

    public static Entity CreateUnmanaged(this World world)
        => world.GetUnmanagedArrayHost<EmptyHList>().Create();

    public static Entity CreateUnmanaged<TEntity>(this World world, in TEntity initial)
        where TEntity : struct, IHList
        => world.TryGetHost<TEntity, UnmanagedArrayEntityHost<TEntity>>(out var host)
            ? host.Create(initial) : CreateInNewHost<TEntity, UnmanagedArrayEntityHost<TEntity>>(world, initial);

    #endregion // UnmanagedArrayHost

    private static Entity CreateInNewHost<TEntity, THost>(World world, TEntity initial)
        where TEntity : struct, IHList
        where THost : notnull, IEntityHost<TEntity>, new()
        => world.AcquireHost<TEntity, THost>().Create(initial);
}

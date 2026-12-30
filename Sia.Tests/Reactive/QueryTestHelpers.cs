namespace Sia.Tests.Reactive;

internal static class QueryTestHelpers
{
    public static Entity[] FindAll<T>(this World world)
        => [..world.Query(Matchers.Of<T>()).Hosts.SelectMany(static host => host)];

    public static Entity FindSingle<T>(this World world)
        => Assert.Single(world.Query(Matchers.Of<T>()).Hosts.SelectMany(static host => host));

    public static Dictionary<TKey, Entity> FindAllByKey<TComponent, TKey>(
        this World world, Func<TComponent, TKey> keySelector)
        where TKey : notnull
        => world.FindAll<TComponent>().ToDictionary(entity => keySelector(entity.Get<TComponent>()));
}

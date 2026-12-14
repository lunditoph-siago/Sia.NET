namespace Sia;

internal static class WorldEntityHostIndexerShared
{
    private static int _index = -1;
    public static int GetNext() => Interlocked.Increment(ref _index);
}

public static class WorldEntityHostIndexer<T>
    where T : class, IReactiveEntityHost
{
    public static int Index { get; } = WorldEntityHostIndexerShared.GetNext();
}

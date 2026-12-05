namespace Sia;

public static class Context<T>
{
    [field: ThreadStatic]
    public static T? Current { get; set; }

    public static void With(T value, Action action)
    {
        var prev = Current;
        Current = value;

        try {
            action();
        }
        finally {
            Current = prev;
        }
    }
}

public static class Context
{
    public static T Get<T>()
        => Context<T>.Current
            ?? throw new NotSupportedException("Context not found: " + typeof(T));
}

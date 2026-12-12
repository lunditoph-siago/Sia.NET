namespace Sia;

public static partial class EntityQueryExtensions
{
    public static void ForSlice<C1, THandler>(
        this IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1>
        => Slice<C1>.Visit(query, ref handler);

    public static void ForSlice<C1, C2, THandler>(
        this IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2>
        => Slice<C1, C2>.Visit(query, ref handler);

    public static void ForSlice<C1, C2, C3, THandler>(
        this IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2, C3>
        => Slice<C1, C2, C3>.Visit(query, ref handler);

    public static void ForSlice<C1, C2, C3, C4, THandler>(
        this IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2, C3, C4>
        => Slice<C1, C2, C3, C4>.Visit(query, ref handler);

    public static void ForSlice<C1, C2, C3, C4, C5, THandler>(
        this IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2, C3, C4, C5>
        => Slice<C1, C2, C3, C4, C5>.Visit(query, ref handler);

    public static void ForSlice<C1, C2, C3, C4, C5, C6, THandler>(
        this IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2, C3, C4, C5, C6>
        => Slice<C1, C2, C3, C4, C5, C6>.Visit(query, ref handler);
}

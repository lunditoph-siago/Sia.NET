using System.Runtime.CompilerServices;
using static Sia.EntityExtensionsCommon;

namespace Sia;

public static partial class EntityQueryExtensions
{
    public readonly record struct HandleData(
        IEntityQuery Query, EntityHostRangeHandler Handler);
    public readonly record struct HandleData<TData>(
        IEntityQuery Query, TData UserData, EntityHostRangeHandler<TData> Handler);

    private static void HandleRange<TData>(
        IEntityQuery query, in TData data, EntityHostRangeHandler<TData> handler, (int, int) range)
    {
        var hosts = query.Hosts;
        var (from, to) = range;
        var remaining = to - from;
        for (var index = 0; ; index++) {
            var host = hosts[index];
            var count = host.Count;
            if (count < 0) {
                throw new InvalidOperationException("Entity host count cannot be negative");
            }
            // Keep the empty range at the end of a host when a partition starts there.
            if (from > count) {
                from -= count;
                continue;
            }

            var take = Math.Min(remaining, count - from);
            HostVersionGuard version = default;
            version.Capture(host);
            handler(host, data, from, from + take);
            version.Check(host);

            remaining -= take;
            if (remaining == 0) return;
            from = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle<TRunner>(
        this IEntityQuery query, EntityHostRangeHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        var count = query.Count;
        if (count == 0) {
            return;
        }
        runner.Run(count, new HandleData(query, handler),
            static (in HandleData data, (int, int) range) =>
                HandleRange(data.Query, data.Handler,
                    static (IEntityHost host, in EntityHostRangeHandler handler, int from, int to) =>
                        handler(host, from, to), range),
            barrier);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle<TRunner, TData>(
        this IEntityQuery query, in TData userData, EntityHostRangeHandler<TData> handler,
        TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        var count = runner is RecordingRange partition ? partition.Count : query.Count;
        if (count == 0) {
            return;
        }
        runner.Run(count, new HandleData<TData>(query, userData, handler),
            static (in HandleData<TData> data, (int, int) range) =>
                HandleRange(data.Query, data.UserData, data.Handler, range),
            barrier);
    }

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle(
        this IEntityQuery query, EntityHostRangeHandler handler)
        => query.Handle(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle<TData>(
        this IEntityQuery query, in TData data, EntityHostRangeHandler<TData> handler)
        => query.Handle(data, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HandleOnParallel(
        this IEntityQuery query, EntityHostRangeHandler handler)
    {
        var barrier = RunnerBarrier.Get();
        query.Handle(handler, ParallelRunner.Default, barrier);
        barrier.WaitAndReturn();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HandleOnParallel<TData>(
        this IEntityQuery query, in TData data, EntityHostRangeHandler<TData> handler)
    {
        var barrier = RunnerBarrier.Get();
        query.Handle(data, handler, ParallelRunner.Default, barrier);
        barrier.WaitAndReturn();
    }

    #endregion // ParallelRunner
}

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using static Sia.EntityExtensionsCommon;

namespace Sia;

public static partial class EntityQueryExtensions
{
    public readonly record struct HandleData(
        IEntityQuery Query, EntityHostRangeHandler Handler);
    public readonly record struct HandleData<TData>(
        IEntityQuery Query, TData UserData, EntityHostRangeHandler<TData> Handler);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle<TRunner>(
        this IEntityQuery query, EntityHostRangeHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        var count = query.Count;
        if (count == 0) {
            return;
        }
        var data = new HandleData(query, handler);
        if (runner is CurrentThreadRunner) Visit(data, (0, count));
        else runner.Run(count, data, Visit, barrier);

        static void Visit(in HandleData data, (int, int) range)
        {
            var hosts = data.Query.Hosts;
            var handler = data.Handler;
            var (from, to) = range;
            var remaining = to - from;
            for (var index = 0; ; index++) {
                var host = hosts[index];
                var count = host.Count;
                if (count < 0) ThrowNegativeHostCount();
                // A partition starting at the end of a host still visits its empty tail.
                if (from > count) {
                    from -= count;
                    continue;
                }

                var take = Math.Min(remaining, count - from);
                HostVersionGuard version = default;
                version.Capture(host);
                handler(host, from, from + take);
                version.Check(host);

                remaining -= take;
                if (remaining == 0) return;
                from = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle<TRunner, TData>(
        this IEntityQuery query, in TData userData, EntityHostRangeHandler<TData> handler,
        TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        var count = runner is ScopedRecordingRunner recording ? recording.Count : query.Count;
        if (count == 0) {
            return;
        }
        var data = new HandleData<TData>(query, userData, handler);
        if (runner is CurrentThreadRunner) Visit(data, (0, count));
        else runner.Run(count, data, Visit, barrier);

        static void Visit(in HandleData<TData> data, (int, int) range)
        {
            var hosts = data.Query.Hosts;
            var handler = data.Handler;
            var userData = data.UserData;
            var (from, to) = range;
            var remaining = to - from;
            for (var index = 0; ; index++) {
                var host = hosts[index];
                var count = host.Count;
                if (count < 0) ThrowNegativeHostCount();
                if (from > count) {
                    from -= count;
                    continue;
                }

                var take = Math.Min(remaining, count - from);
                HostVersionGuard version = default;
                version.Capture(host);
                handler(host, userData, from, from + take);
                version.Check(host);

                remaining -= take;
                if (remaining == 0) return;
                from = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowNegativeHostCount()
        => throw new InvalidOperationException("Entity host count cannot be negative");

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
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.Handle(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HandleOnParallel<TData>(
        this IEntityQuery query, in TData data, EntityHostRangeHandler<TData> handler)
        => RunnerBarrier.Run((query, data, handler), static (args, barrier) =>
            args.query.Handle(args.data, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner
}

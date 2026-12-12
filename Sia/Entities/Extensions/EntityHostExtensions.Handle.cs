using System.Runtime.CompilerServices;
using static Sia.EntityExtensionsCommon;

namespace Sia;

public static partial class EntityHostExtensions
{
    private readonly record struct HandleData(
        IEntityHost Host, EntityHostRangeHandler Handler);
    private readonly record struct HandleData<TData>(
        IEntityHost Host, TData UserData, EntityHostRangeHandler<TData> Handler);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle<TRunner>(
        this IEntityHost host, EntityHostRangeHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        var count = runner is ScopedRecordingRunner recording ? recording.Count : host.Count;
        if (count == 0) {
            return;
        }
        runner.Run(count, new(host, handler),
            static (in HandleData data, (int, int) range) => {
                var host = data.Host;
                HostVersionGuard version = default;
                version.Capture(host);
                data.Handler(host, range.Item1, range.Item2);
                version.Check(host);
            },
            barrier);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle<TRunner, TData>(
        this IEntityHost host, in TData userData, EntityHostRangeHandler<TData> handler,
        TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        var count = runner is ScopedRecordingRunner recording ? recording.Count : host.Count;
        if (count == 0) {
            return;
        }
        runner.Run(count, new(host, userData, handler),
            static (in HandleData<TData> data, (int, int) range) => {
                var host = data.Host;
                HostVersionGuard version = default;
                version.Capture(host);
                data.Handler(host, data.UserData, range.Item1, range.Item2);
                version.Check(host);
            },
            barrier);
    }

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle(
        this IEntityHost host, EntityHostRangeHandler handler)
        => host.Handle(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Handle<TData>(
        this IEntityHost host, in TData data, EntityHostRangeHandler<TData> handler)
        => host.Handle(data, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HandleOnParallel(
        this IEntityHost host, EntityHostRangeHandler handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.Handle(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HandleOnParallel<TData>(
        this IEntityHost host, in TData data, EntityHostRangeHandler<TData> handler)
        => RunnerBarrier.Run((host, data, handler), static (args, barrier) =>
            args.host.Handle(args.data, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner
}

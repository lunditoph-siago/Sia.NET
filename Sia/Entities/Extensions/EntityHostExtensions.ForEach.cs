using System.Runtime.CompilerServices;
using static Sia.EntityExtensionsCommon;

namespace Sia;

public static partial class EntityHostExtensions
{
    #region ForEach

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner>(
        this IEntityHost host, EntityHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, VisitEntities, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner, TData>(
        this IEntityHost host, in TData userData, EntityHandler<TData> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), VisitEntities, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner>(
        this IEntityHost host, SimpleEntityHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.ForEach(handler,
            static (in SimpleEntityHandler handler, Entity entity)
                => handler(entity), runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner, TData>(
        this IEntityHost host, in TData userData, SimpleEntityHandler<TData> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.ForEach((handler, userData),
            static (in (SimpleEntityHandler<TData> Handler, TData UserData) data, Entity entity)
                => data.Handler(data.UserData, entity), runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach(this IEntityHost host, EntityHandler handler)
        => host.ForEach(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TData>(
        this IEntityHost host, in TData data, EntityHandler<TData> handler)
        => host.ForEach(data, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach(this IEntityHost host, SimpleEntityHandler handler)
        => host.ForEach(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TData>(
        this IEntityHost host, in TData data, SimpleEntityHandler<TData> handler)
        => host.ForEach(data, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel(this IEntityHost host, EntityHandler handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForEach(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel<TData>(
        this IEntityHost host, in TData data, EntityHandler<TData> handler)
        => RunnerBarrier.Run((host, data, handler), static (args, barrier) =>
            args.host.ForEach(args.data, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel(this IEntityHost host, SimpleEntityHandler handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForEach(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel<TData>(
        this IEntityHost host, in TData data, SimpleEntityHandler<TData> handler)
        => RunnerBarrier.Run((host, data, handler), static (args, barrier) =>
            args.host.ForEach(args.data, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForEach

    #region ForSlice

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1>(
        this IEntityHost host, ComponentHandler<C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2>(
        this IEntityHost host, ComponentHandler<C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3>(
        this IEntityHost host, ComponentHandler<C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2, C3>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2, C3, C4>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2, C3, C4, C5>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2, C3, C4, C5, C6>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2, C3>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2, C3, C4>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2, C3, C4, C5>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2, C3, C4, C5, C6>.Visit, runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1>(
        this IEntityHost host, ComponentHandler<C1> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2>(
        this IEntityHost host, ComponentHandler<C1, C2> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3>(
        this IEntityHost host, ComponentHandler<C1, C2, C3> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4, C5> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1>(
        this IEntityHost host, ComponentHandler<C1> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2>(
        this IEntityHost host, ComponentHandler<C1, C2> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3>(
        this IEntityHost host, ComponentHandler<C1, C2, C3> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForSlice

    #region ForSlice_WithEntity

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1>(
        this IEntityHost host, ComponentHandlerWithEntity<C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2, C3>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2, C3, C4>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2, C3, C4, C5>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle(handler, Slice<C1, C2, C3, C4, C5, C6>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2, C3>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2, C3, C4>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2, C3, C4, C5>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => host.Handle((userData, handler), Slice<C1, C2, C3, C4, C5, C6>.VisitWithEntity, runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1>(
        this IEntityHost host, ComponentHandlerWithEntity<C1> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler)
        => host.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler)
        => host.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1>(
        this IEntityHost host, ComponentHandlerWithEntity<C1> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((host, handler), static (args, barrier) =>
            args.host.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityHost host, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((host, userData, handler), static (args, barrier) =>
            args.host.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForSlice_WithEntity
}

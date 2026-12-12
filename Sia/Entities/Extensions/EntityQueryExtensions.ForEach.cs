using System.Runtime.CompilerServices;
using static Sia.EntityExtensionsCommon;

namespace Sia;

public static partial class EntityQueryExtensions
{
    #region ForEach

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner>(
        this IEntityQuery query, EntityHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, VisitEntities, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner, TData>(
        this IEntityQuery query, in TData userData, EntityHandler<TData> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), VisitEntities, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner>(
        this IEntityQuery query, SimpleEntityHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.ForEach(handler,
            static (in SimpleEntityHandler handler, Entity entity)
                => handler(entity), runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner, TData>(
        this IEntityQuery query, in TData userData, SimpleEntityHandler<TData> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.ForEach((handler, userData),
            static (in (SimpleEntityHandler<TData> Handler, TData UserData) data, Entity entity)
                => data.Handler(data.UserData, entity), runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach(this IEntityQuery query, EntityHandler handler)
        => query.ForEach(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TData>(
        this IEntityQuery query, in TData data, EntityHandler<TData> handler)
        => query.ForEach(data, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach(this IEntityQuery query, SimpleEntityHandler handler)
        => query.ForEach(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TData>(
        this IEntityQuery query, in TData data, SimpleEntityHandler<TData> handler)
        => query.ForEach(data, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel(this IEntityQuery query, EntityHandler handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForEach(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel<TData>(
        this IEntityQuery query, in TData data, EntityHandler<TData> handler)
        => RunnerBarrier.Run((query, data, handler), static (args, barrier) =>
            args.query.ForEach(args.data, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel(this IEntityQuery query, SimpleEntityHandler handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForEach(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel<TData>(
        this IEntityQuery query, in TData data, SimpleEntityHandler<TData> handler)
        => RunnerBarrier.Run((query, data, handler), static (args, barrier) =>
            args.query.ForEach(args.data, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForEach

    #region ForSlice

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1>(
        this IEntityQuery query, ComponentHandler<C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2>(
        this IEntityQuery query, ComponentHandler<C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2, C3>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2, C3, C4>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2, C3, C4, C5>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2, C3, C4, C5, C6>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2, C3>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2, C3, C4>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2, C3, C4, C5>.Visit, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2, C3, C4, C5, C6>.Visit, runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1>(
        this IEntityQuery query, ComponentHandler<C1> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2>(
        this IEntityQuery query, ComponentHandler<C1, C2> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1>(
        this IEntityQuery query, ComponentHandler<C1> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2>(
        this IEntityQuery query, ComponentHandler<C1, C2> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForSlice

    #region ForSlice_WithEntity

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2, C3>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2, C3, C4>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2, C3, C4, C5>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler, Slice<C1, C2, C3, C4, C5, C6>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2, C3>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2, C3, C4>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2, C3, C4, C5>.VisitWithEntity, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler), Slice<C1, C2, C3, C4, C5, C6>.VisitWithEntity, runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForSlice_WithEntity
}

using static Sia.EntityExtensionsCommon;

namespace Sia;

public static partial class EntityHostExtensions
{
    private static void RecordRange<TRunner, TData, TResult>(
        IEntityHost host, Span<TResult> destination, in TData data,
        EntityHostRangeHandler<RecordData<TData, TResult>> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => EntityExtensionsCommon.RecordRange(destination, host.Count, (host, data, handler), runner, barrier,
            static (in args, output, range) => HandleRange(args.host,
                new RecordData<TData, TResult>(args.data, output), args.handler, range));

    #region Record

    public static void Record<TRunner, TResult>(
        this IEntityHost host, Span<TResult> span, EntityRecorder<TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, RecordEntities<TResult>, runner, barrier);

    public static void Record<TRunner, TData, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, EntityRecorder<TData, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), RecordEntities<TData, TResult>, runner, barrier);

    private static void IdEntityRecorder(Entity entity, out Entity result)
        => result = entity;

    public static void Record<TRunner>(
        this IEntityHost host, Span<Entity> span, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        if (runner is CurrentThreadRunner) {
            host.Record(span);
            return;
        }
        host.Record(span, IdEntityRecorder, runner, barrier);
    }

    #region CurrentThreadRunner

    public static void Record<TResult>(
        this IEntityHost host, Span<TResult> span, EntityRecorder<TResult> recorder)
        => host.Record(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void Record<TData, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, EntityRecorder<TData, TResult> recorder)
        => host.Record(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void Record(
        this IEntityHost host, Span<Entity> span)
    {
        var count = host.Count;
        GuardSpanLength(span, count);
        if (count == 0) {
            return;
        }
        var destination = span[..count];
        HostVersionGuard version = default;
        version.Capture(host);
        for (var index = 0; index < destination.Length; index++) {
            destination[index] = host.GetEntity(index);
        }
        version.Check(host);
    }

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    public static void RecordOnParallel<TResult>(
        this IEntityHost host, Span<TResult> span, EntityRecorder<TResult> recorder)
        => host.Record(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordOnParallel<TData, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, EntityRecorder<TData, TResult> recorder)
        => host.Record(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordOnParallel(
        this IEntityHost host, Span<Entity> span)
        => host.Record(span, IdEntityRecorder, ParallelRunner.Default, barrier: null);

    #endregion // ParallelRunner

    #endregion // Record

    #region RecordSlices

    public static void RecordSlices<TRunner, C1, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1>.Record<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2>.Record<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2, C3>.Record<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2, C3, C4>.Record<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2, C3, C4, C5>.Record<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, C6, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2, C3, C4, C5, C6>.Record<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1>.Record<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2>.Record<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2, C3>.Record<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2, C3, C4>.Record<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2, C3, C4, C5>.Record<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, C6, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2, C3, C4, C5, C6>.Record<TData, TResult>, runner, barrier);

    #region CurrentThreadRunner

    public static void RecordSlices<C1, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, C6, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, C6, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    public static void RecordSlicesOnParallel<C1, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, C6, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, C6, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    #endregion // ParallelRunner

    #endregion // RecordSlices

    #region RecordSlices_WithEntity

    public static void RecordSlices<TRunner, C1, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1>.RecordWithEntity<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2>.RecordWithEntity<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2, C3>.RecordWithEntity<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2, C3, C4>.RecordWithEntity<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2, C3, C4, C5>.RecordWithEntity<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, C6, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, recorder, Slice<C1, C2, C3, C4, C5, C6>.RecordWithEntity<TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1>.RecordWithEntity<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2>.RecordWithEntity<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2, C3>.RecordWithEntity<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2, C3, C4>.RecordWithEntity<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2, C3, C4, C5>.RecordWithEntity<TData, TResult>, runner, barrier);

    public static void RecordSlices<TRunner, TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, C6, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => RecordRange(host, span, (userData, recorder), Slice<C1, C2, C3, C4, C5, C6>.RecordWithEntity<TData, TResult>, runner, barrier);

    #region CurrentThreadRunner

    public static void RecordSlices<C1, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, C6, TResult> recorder)
        => host.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, C6, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    public static void RecordSlicesOnParallel<C1, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, C6, TResult> recorder)
        => host.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityHost host, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, C6, TResult> recorder)
        => host.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    #endregion // ParallelRunner

    #endregion // RecordSlices_WithEntity
}

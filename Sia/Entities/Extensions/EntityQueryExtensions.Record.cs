#pragma warning disable CS8500 // This takes the address of, gets the size of, or declares a pointer to a managed type

using static Sia.EntityExtensionsCommon;

namespace Sia;

/// <remarks>Record and RecordSlices wait for callbacks that have borrowed the destination before returning.
/// Recorders write directly to it, including writes made before a failure. The call reports the error.
/// A supplied barrier tracks completion alongside the caller's other work.</remarks>
public static partial class EntityQueryExtensions
{
    #region Record

    public static unsafe void Record<TRunner, TResult>(
        this IEntityQuery query, Span<TResult> span, EntityRecorder<TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.Handle(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (IEntityHost host, in RecordData<EntityRecorder<TResult>, TResult> data, int from, int to) => {
                    var recorder = data.Recorder;

                    for (var i = from; i != to; ++i) {
                        recorder(host.GetEntity(i),
                            out data.Output.Next());
                    }
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void Record<TRunner, TData, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, EntityRecorder<TData, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.Handle(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (IEntityHost host, in EntityRecordData<TData, TResult> data, int from, int to) => {
                    var recorder = data.Recorder;
                    ref readonly var userData = ref data.UserData;

                    for (var i = from; i != to; ++i) {
                        recorder(userData, host.GetEntity(i),
                            out data.Output.Next());
                    }
                }, recording.Runner, barrier: null);
        }
    }

    public static void Record<TRunner>(
        this IEntityQuery query, Span<Entity> span, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Record(span, RecordIdentity, runner, barrier);

    #region CurrentThreadRunner

    public static void Record<TResult>(
        this IEntityQuery query, Span<TResult> span, EntityRecorder<TResult> recorder)
        => query.Record(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void Record<TData, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, EntityRecorder<TData, TResult> recorder)
        => query.Record(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void Record(
        this IEntityQuery query, Span<Entity> span)
        => query.Record(span, RecordIdentity, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    public static void RecordOnParallel<TResult>(
        this IEntityQuery query, Span<TResult> span, EntityRecorder<TResult> recorder)
        => query.Record(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordOnParallel<TData, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, EntityRecorder<TData, TResult> recorder)
        => query.Record(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordOnParallel(
        this IEntityQuery query, Span<Entity> span)
        => query.Record(span, RecordIdentity, ParallelRunner.Default, barrier: null);

    #endregion // ParallelRunner

    #endregion // Record

    #region RecordSlices

    public static unsafe void RecordSlices<TRunner, C1, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<ComponentRecorder<C1, TResult>, TResult> data, ref C1 c1) => {
                    data.Recorder(ref c1,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<ComponentRecorder<C1, C2, TResult>, TResult> data, ref C1 c1, ref C2 c2) => {
                    data.Recorder(ref c1, ref c2,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<ComponentRecorder<C1, C2, C3, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3) => {
                    data.Recorder(ref c1, ref c2, ref c3,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<ComponentRecorder<C1, C2, C3, C4, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4) => {
                    data.Recorder(ref c1, ref c2, ref c3, ref c4,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<ComponentRecorder<C1, C2, C3, C4, C5, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5) => {
                    data.Recorder(ref c1, ref c2, ref c3, ref c4, ref c5,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, C6, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<ComponentRecorder<C1, C2, C3, C4, C5, C6, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6) => {
                    data.Recorder(ref c1, ref c2, ref c3, ref c4, ref c5, ref c6,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<TData, DataComponentRecorder<TData, C1, TResult>, TResult> data, ref C1 c1) => {
                    data.Recorder(data.UserData,
                        ref c1,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<TData, DataComponentRecorder<TData, C1, C2, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2) => {
                    data.Recorder(data.UserData,
                        ref c1, ref c2,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<TData, DataComponentRecorder<TData, C1, C2, C3, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3) => {
                    data.Recorder(data.UserData,
                        ref c1, ref c2, ref c3,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<TData, DataComponentRecorder<TData, C1, C2, C3, C4, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4) => {
                    data.Recorder(data.UserData,
                        ref c1, ref c2, ref c3, ref c4,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<TData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5) => {
                    data.Recorder(data.UserData,
                        ref c1, ref c2, ref c3, ref c4, ref c5,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, C6, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (in RecordData<TData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, C6, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6) => {
                    data.Recorder(data.UserData,
                        ref c1, ref c2, ref c3, ref c4, ref c5, ref c6,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    #region CurrentThreadRunner

    public static void RecordSlices<C1, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, C6, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, C6, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    public static void RecordSlicesOnParallel<C1, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorder<C1, C2, C3, C4, C5, C6, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, C6, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    #endregion // ParallelRunner

    #endregion // RecordSlices

    #region RecordSlices_WithEntity

    public static unsafe void RecordSlices<TRunner, C1, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity, in RecordData<ComponentRecorderWithEntity<C1, TResult>, TResult> data, ref C1 c1) => {
                    data.Recorder(entity,
                        ref c1,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<ComponentRecorderWithEntity<C1, C2, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2) => {
                    data.Recorder(entity,
                        ref c1, ref c2,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<ComponentRecorderWithEntity<C1, C2, C3, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3) => {
                    data.Recorder(entity,
                        ref c1, ref c2, ref c3,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<ComponentRecorderWithEntity<C1, C2, C3, C4, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4) => {
                    data.Recorder(entity,
                        ref c1, ref c2, ref c3, ref c4,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<ComponentRecorderWithEntity<C1, C2, C3, C4, C5, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5) => {
                    data.Recorder(entity,
                        ref c1, ref c2, ref c3, ref c4, ref c5,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, C6, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<ComponentRecorderWithEntity<C1, C2, C3, C4, C5, C6, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6) => {
                    data.Recorder(entity,
                        ref c1, ref c2, ref c3, ref c4, ref c5, ref c6,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<TData, DataComponentRecorderWithEntity<TData, C1, TResult>, TResult> data,
                    ref C1 c1) => {
                    data.Recorder(entity, data.UserData,
                        ref c1,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<TData, DataComponentRecorderWithEntity<TData, C1, C2, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2) => {
                    data.Recorder(entity, data.UserData,
                        ref c1, ref c2,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<TData, DataComponentRecorderWithEntity<TData, C1, C2, C3, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3) => {
                    data.Recorder(entity, data.UserData,
                        ref c1, ref c2, ref c3,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<TData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4) => {
                    data.Recorder(entity, data.UserData,
                        ref c1, ref c2, ref c3, ref c4,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<TData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5) => {
                    data.Recorder(entity, data.UserData,
                        ref c1, ref c2, ref c3, ref c4, ref c5,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    public static unsafe void RecordSlices<TRunner, TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, C6, TResult> recorder, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
    {
        using var recording = new RecordingScope<TResult, TRunner>(span, query.Count, runner, barrier);
        if (recording.IsEmpty) return;

        var index = -1;
        fixed (TResult* pointer = recording.Destination) {
            query.ForSlice(
                new(in userData, recorder, recording.GetOutput(pointer, &index)),
                static (Entity entity,
                    in RecordData<TData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, C6, TResult>, TResult> data,
                    ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6) => {
                    data.Recorder(entity, data.UserData,
                        ref c1, ref c2, ref c3, ref c4, ref c5, ref c6,
                        out data.Output.Next());
                }, recording.Runner, barrier: null);
        }
    }

    #region CurrentThreadRunner

    public static void RecordSlices<C1, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, C6, TResult> recorder)
        => query.RecordSlices(span, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    public static void RecordSlices<TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, C6, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    public static void RecordSlicesOnParallel<C1, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, ComponentRecorderWithEntity<C1, C2, C3, C4, C5, C6, TResult> recorder)
        => query.RecordSlices(span, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, C5, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    public static void RecordSlicesOnParallel<TData, C1, C2, C3, C4, C5, C6, TResult>(
        this IEntityQuery query, Span<TResult> span, in TData userData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, C6, TResult> recorder)
        => query.RecordSlices(span, userData, recorder, ParallelRunner.Default, barrier: null);

    #endregion // ParallelRunner

    #endregion // RecordSlices_WithEntity
}

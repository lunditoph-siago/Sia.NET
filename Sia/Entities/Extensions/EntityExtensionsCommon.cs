using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

internal static class EntityExtensionsCommon
{
    public static void InvokeRangeHandler(IEntityHost host, in EntityHostRangeHandler handler, int from, int to)
        => handler(host, from, to);

    public static void VisitEntities(IEntityHost host, in EntityHandler handler, int from, int to)
    {
        for (var i = from; i < to; i++) {
            handler(host.GetEntity(i));
        }
    }

    public static void VisitEntities<TData>(
        IEntityHost host, in (TData Data, EntityHandler<TData> Handler) entry, int from, int to)
    {
        for (var i = from; i < to; i++) {
            entry.Handler(entry.Data, host.GetEntity(i));
        }
    }

    public readonly struct RecordData<TData, TResult>(TData value, RecordingOutput<TResult> output)
    {
        public readonly TData Value = value;
        public readonly RecordingOutput<TResult> Output = output;
    }

    public static void RecordEntities<TResult>(
        IEntityHost host, in RecordData<EntityRecorder<TResult>, TResult> data, int from, int to)
    {
        for (var i = from; i < to; i++) {
            data.Value(host.GetEntity(i), out data.Output.Next());
        }
    }

    public static void RecordEntities<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, EntityRecorder<TData, TResult> Recorder), TResult> data,
        int from, int to)
    {
        for (var i = from; i < to; i++) {
            data.Value.Recorder(data.Value.UserData, host.GetEntity(i), out data.Output.Next());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GuardSpanLength<TResult>(Span<TResult> span, int requiredSize)
    {
        if ((uint)span.Length < (uint)requiredSize) {
            throw new ArgumentException("Span length is not sufficient");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GuardSequentialBytes(IEntityHost host, Span<byte> bytes)
    {
        if (host.TryGetSequentialBytes(out var current)
            && !Unsafe.AreSame(
                ref MemoryMarshal.GetReference(current),
                ref MemoryMarshal.GetReference(bytes))) {
            throw new InvalidOperationException(
                "Entity host storage was reallocated during the iteration");
        }
    }

#pragma warning disable CS8500 // Recording borrows a pinned Span<TResult>, including managed result types.
    internal delegate void RecordAction<TData, TResult>(
        in TData data, RecordingOutput<TResult> output, (int, int) range);

    internal readonly unsafe struct RecordingOutput<TResult>(TResult** cursor)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref TResult Next() => ref *(*cursor)++;
    }

    private readonly unsafe struct RecordingJob<TData, TResult>(
        int count, in TData data, TResult* destination, RecordAction<TData, TResult> action)
    {
        public readonly int Count = count;
        private readonly TData _data = data;

        public void Record((int, int) range, int offset)
        {
            // The same cursor follows a query partition across all of its hosts.
            var cursor = destination + offset;
            action(_data, new(&cursor), range);
        }
    }

    public static unsafe void RecordRange<TRunner, TData, TResult>(
        Span<TResult> destination, int count, in TData data, TRunner runner, RunnerBarrier? barrier,
        RecordAction<TData, TResult> action)
        where TRunner : IRunner
    {
        GuardSpanLength(destination, count);
        if (count == 0) return;

        var parallel = runner is ParallelRunner candidate && candidate.GetType() == typeof(ParallelRunner)
            ? candidate : null;
        if (runner is CurrentThreadRunner || parallel?.IsCurrentWorker == true) {
            fixed (TResult* pointer = destination) {
                var cursor = pointer;
                action(data, new(&cursor), (0, count));
            }
            return;
        }

        barrier?.AddParticipants(1);
        try {
            fixed (TResult* pointer = destination) {
                var job = new RecordingJob<TData, TResult>(count, data, pointer, action);
                if (parallel != null) {
                    RunParallel(parallel, job);
                }
                else {
                    RunWithLease(runner, job);
                }
            }
        }
        finally {
            barrier?.Signal();
        }
    }

    private static void RunParallel<TData, TResult>(ParallelRunner runner, in RecordingJob<TData, TResult> job)
        => RunnerBarrier.Run((runner, job), static (args, barrier) =>
            args.runner.Run(args.job.Count, args.job,
                static (in RecordingJob<TData, TResult> job, (int, int) range) => job.Record(range, range.Item1),
                barrier));

    private static void RunWithLease<TRunner, TData, TResult>(TRunner runner, in RecordingJob<TData, TResult> job)
        where TRunner : IRunner
    {
        var lease = new RecordingLease<TData, TResult>(job);
        var completion = new RunnerBarrier(isOwned: true);
        try {
            runner.Run(job.Count, lease,
                static (in RecordingLease<TData, TResult> lease, (int, int) range) => lease.Invoke(range),
                completion);
        }
        catch {
            try {
                lease.Close();
            }
            catch (ThreadInterruptedException) { }
            completion.RequestCallbackCompletion();
            throw;
        }

        int completed;
        try {
            completion.Wait();
        }
        finally {
            completed = lease.Close();
        }
        if (completed != job.Count) {
            throw new InvalidOperationException("The runner did not complete the recording work");
        }
    }

    private sealed class RecordingLease<TData, TResult>(in RecordingJob<TData, TResult> job)
    {
        private const int Closed = int.MinValue;
        private RecordingJob<TData, TResult> _job = job;
        private int _state;
        private int _completed;
        private long _reserved;

        private bool TryEnter()
        {
            while (true) {
                var state = Volatile.Read(ref _state);
                if (state < 0) return false;
                if (Interlocked.CompareExchange(ref _state, state + 1, state) == state) return true;
            }
        }

        public void Invoke((int, int) range)
        {
            if (!TryEnter()) return;
            try {
                var (from, to) = range;
                if ((uint)from > (uint)to || (uint)to > (uint)_job.Count) {
                    throw new ArgumentOutOfRangeException(nameof(range));
                }

                // Custom runners can dispatch ranges out of order or more than once.
                var length = to - from;
                var end = Interlocked.Add(ref _reserved, length);
                if (end > _job.Count) {
                    throw new InvalidOperationException("Recording exceeded the destination length");
                }
                _job.Record(range, (int)end - length);
                Interlocked.Add(ref _completed, length);
            }
            finally {
                Interlocked.Decrement(ref _state);
            }
        }

        public int Close()
        {
            Interlocked.Or(ref _state, Closed);
            ThreadInterruptedException? interruption = null;
            var spinner = new SpinWait();
            while (Volatile.Read(ref _state) != Closed) {
                try {
                    spinner.SpinOnce();
                }
                catch (ThreadInterruptedException exception) {
                    interruption ??= exception;
                }
            }
            _job = default;
            if (interruption != null) {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(interruption);
            }
            return Volatile.Read(ref _completed);
        }
    }
#pragma warning restore CS8500
}

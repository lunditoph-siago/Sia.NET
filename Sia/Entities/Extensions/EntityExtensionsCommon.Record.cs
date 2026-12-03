using System.Runtime.CompilerServices;

namespace Sia;

internal static partial class EntityExtensionsCommon
{
    public static void RecordIdentity(Entity entity, out Entity result) => result = entity;

    public readonly struct RecordData<TRecorder, TResult>(TRecorder recorder, RecordingOutput<TResult> output)
    {
        public readonly TRecorder Recorder = recorder;
        public readonly RecordingOutput<TResult> Output = output;
    }

    public readonly struct RecordData<TData, TRecorder, TResult>(
        in TData userData, TRecorder recorder, RecordingOutput<TResult> output)
    {
        public readonly TData UserData = userData;
        public readonly TRecorder Recorder = recorder;
        public readonly RecordingOutput<TResult> Output = output;
    }

    public readonly struct EntityRecordData<TData, TResult>(
        in TData userData, EntityRecorder<TData, TResult> recorder, RecordingOutput<TResult> output)
    {
        public readonly TData UserData = userData;
        public readonly EntityRecorder<TData, TResult> Recorder = recorder;
        public readonly RecordingOutput<TResult> Output = output;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GuardSpanLength<TResult>(Span<TResult> span, int requiredSize)
    {
        if (span.Length < requiredSize) {
            throw new ArgumentException("Span length is not sufficient");
        }
    }

#pragma warning disable CS8500 // Recording borrows a pinned Span<TResult>, including managed result types.
    internal readonly ref struct RecordingScope<TResult, TRunner>
        where TRunner : IRunner
    {
        public Span<TResult> Destination { get; }
        private readonly RecordingDestination<TResult>? _leasedDestination;
        private readonly RunnerBarrier? _callerBarrier;
        private readonly bool _usesSequentialCursor;

        public RecordingScope(Span<TResult> destination, int count, TRunner runner, RunnerBarrier? barrier)
        {
            GuardSpanLength(destination, count);
            Destination = destination[..count];
            if (Destination.IsEmpty) return;

            var parallel = runner is ParallelRunner candidate && candidate.GetType() == typeof(ParallelRunner)
                ? candidate : null;
            var inline = runner is CurrentThreadRunner || parallel?.IsCurrentWorker == true;
            _usesSequentialCursor = inline;
            if (!inline) {
                if (parallel != null) {
                    _usesSequentialCursor = parallel.DegreeOfParallelism == 1;
                }
                else {
                    _leasedDestination = new();
                }
            }
            Runner = new(runner, inline, _leasedDestination);
            if (!inline && barrier != null) {
                barrier.AddParticipants(1);
                _callerBarrier = barrier;
            }
        }

        public bool IsEmpty => Destination.IsEmpty;
        public ScopedRecordingRunner<TRunner> Runner { get; }

        public unsafe RecordingOutput<TResult> GetOutput(TResult* pointer, int* index)
        {
            if (_leasedDestination is { } destination) {
                destination.Open(pointer, Destination.Length);
                return new(destination);
            }
            return new(pointer, index, Destination.Length, _usesSequentialCursor);
        }

        public void Dispose() => _callerBarrier?.Signal();
    }

    internal readonly unsafe struct RecordingOutput<TResult>
    {
        private readonly TResult* _pointer;
        private readonly int* _cursor;
        private readonly int _length;
        private readonly bool _usesSequentialCursor;
        private readonly RecordingDestination<TResult>? _leasedDestination;

        public RecordingOutput(TResult* pointer, int* cursor, int length, bool usesSequentialCursor)
        {
            _pointer = pointer;
            _cursor = cursor;
            _length = length;
            _usesSequentialCursor = usesSequentialCursor;
        }

        public RecordingOutput(RecordingDestination<TResult> destination) => _leasedDestination = destination;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref TResult Next()
        {
            if (_leasedDestination is { } destination) {
                return ref destination.Next();
            }
            var index = _usesSequentialCursor ? ++*_cursor : Interlocked.Increment(ref *_cursor);
            if ((uint)index >= (uint)_length) {
                throw new InvalidOperationException("Recording exceeded the destination length");
            }
            return ref _pointer[index];
        }
    }

    internal class RecordingLease
    {
        private const int Closed = int.MinValue;
        private int _state;
        private int _completed;

        public bool TryEnter()
        {
            while (true) {
                var state = Volatile.Read(ref _state);
                if (state < 0) {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _state, state + 1, state) == state) {
                    return true;
                }
            }
        }

        public void Exit(int completed)
        {
            Interlocked.Add(ref _completed, completed);
            Interlocked.Decrement(ref _state);
        }

        public virtual int Close()
        {
            // The sign bit closes admission. The other bits count callbacks still
            // allowed to borrow host storage. Close admission before any wait.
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
            if (interruption != null) {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(interruption);
            }
            return Volatile.Read(ref _completed);
        }
    }

    // An external runner may retain a job. Close admission and drain active callbacks
    // before removing their only reference to the pinned destination.
    internal sealed unsafe class RecordingDestination<TResult> : RecordingLease
    {
        private TResult* _pointer;
        private int _length;
        private int _index = -1;

        public void Open(TResult* pointer, int length)
        {
            _pointer = pointer;
            _length = length;
        }

        public ref TResult Next()
        {
            var index = Interlocked.Increment(ref _index);
            if ((uint)index >= (uint)_length) {
                throw new InvalidOperationException("Recording exceeded the destination length");
            }
            return ref _pointer[index];
        }

        public override int Close()
        {
            try {
                return base.Close();
            }
            finally {
                _pointer = null;
            }
        }
    }

    internal readonly struct ScopedRecordingRunner<TRunner>(TRunner runner, bool inline, RecordingLease? lease)
        : IRunner where TRunner : IRunner
    {
        private readonly record struct ScopedJob<TData>(
            int Count, TData Data, GroupAction<TData> Action, RecordingLease Lease);

        public void Run<TData>(int taskCount, in TData data, GroupAction<TData> action, RunnerBarrier? barrier)
        {
            if (inline) {
                CurrentThreadRunner.Instance.Run(taskCount, data, action, barrier);
                return;
            }
            if (lease is { } recordingLease) {
                RunWithLease(taskCount, data, action, recordingLease);
                return;
            }

            var completion = RunnerBarrier.RentForRecording();
            try {
                runner.Run(taskCount, data, action, completion);
            }
            catch {
                try {
                    completion.WaitAndReturnForRecording();
                }
                catch {
                    // Preserve the submission failure after draining accepted work.
                }
                throw;
            }
            completion.WaitAndReturnForRecording();
        }

        private void RunWithLease<TData>(int taskCount, in TData data, GroupAction<TData> action, RecordingLease recordingLease)
        {
            // External runners may retain a barrier after a failed submission.
            // Keep their barrier unpooled and stop late jobs before they borrow host storage.
            var completion = new RunnerBarrier(isRecording: true);
            try {
                runner.Run(taskCount, new ScopedJob<TData>(taskCount, data, action, recordingLease), Invoke, completion);
            }
            catch {
                try {
                    recordingLease.Close();
                }
                catch (ThreadInterruptedException) {
                    // Close has drained every admitted callback. Keep the submission error.
                }
                completion.RequestCallbackCompletion();
                throw;
            }

            int totalCompleted;
            try {
                completion.Wait();
            }
            finally {
                totalCompleted = recordingLease.Close();
            }
            if (totalCompleted != taskCount) {
                throw new InvalidOperationException("The runner did not complete the recording work");
            }

            static void Invoke(in ScopedJob<TData> job, (int, int) range)
            {
                if (!job.Lease.TryEnter()) return;
                var completed = 0;
                try {
                    var (from, to) = range;
                    if ((uint)from > (uint)to || (uint)to > (uint)job.Count) {
                        throw new ArgumentOutOfRangeException(nameof(range));
                    }
                    job.Action(job.Data, range);
                    completed = to - from;
                }
                finally {
                    job.Lease.Exit(completed);
                }
            }
        }

        public void Run(Action action, RunnerBarrier? barrier)
            => Run(1, action, static (in Action callback, (int, int) _) => callback(), barrier);

        public void Run<TData>(in TData data, InAction<TData> action, RunnerBarrier? barrier)
            => Run(1, (data, action),
                static (in (TData Data, InAction<TData> Action) entry, (int, int) _) => entry.Action(entry.Data), barrier);

        public void Run(int taskCount, GroupAction action, RunnerBarrier? barrier)
            => Run(taskCount, action, static (in GroupAction callback, (int, int) range) => callback(range), barrier);

        public void Dispose() { }
    }
#pragma warning restore CS8500
}

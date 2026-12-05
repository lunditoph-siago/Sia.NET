using Microsoft.Extensions.ObjectPool;

namespace Sia;

public sealed class RunnerBarrier
{
    private sealed class PoolPolicy(bool isRecording = false) : IPooledObjectPolicy<RunnerBarrier>
    {
        public RunnerBarrier Create() => new(isRecording);
        public bool Return(RunnerBarrier barrier)
        {
            var parCount = barrier.ParticipantCount;
            if (parCount != 0) {
                barrier.RemoveParticipants(parCount);
            }
#if BROWSER
            barrier._remaining = 0;
#endif
            barrier._exception = null;
            barrier._secondaryFailures = null;
            return true;
        }
    }

    private readonly record struct CallbackEntry(Action<object?> Callback, object? UserData);

    private sealed class CallbackList
    {
        private const int Capacity = 32;
        private CallbackEntry _first;
        private CallbackEntry[]? _additional;
        private TaskCompletionSource? _completion;
        private int _count;
        private int _invokingThread;

        public void Add(RunnerBarrier barrier, CallbackEntry entry, int participantCount)
        {
            lock (this) {
                if (_count == Capacity) {
                    throw new InvalidOperationException("RunnerBarrier can only have 32 callbacks");
                }
                ref var slot = ref _first;
                if (_count != 0) {
                    slot = ref (_additional ??= new CallbackEntry[Capacity - 1])[_count - 1];
                }
                if (participantCount != 0) barrier.AddParticipants(participantCount);
                slot = entry;
                _count++;
            }
        }

        public Outcome<Exception> Invoke(RunnerBarrier barrier, bool recordFailures)
        {
            var thread = Environment.CurrentManagedThreadId;
            int count;
            while (true) {
                Task completion;
                lock (this) {
                    if (_invokingThread == 0) {
                        count = _count;
                        if (count == 0) return default;
                        _invokingThread = thread;
                        break;
                    }
                    if (_invokingThread == thread) return default;
                    completion = (_completion ??= new()).Task;
                }
                completion.GetAwaiter().GetResult();
            }

            var result = Outcome<Exception>.Success;
            try {
                var index = 0;
                while (true) {
                    for (; index < count; ++index) {
                        var entry = index == 0 ? _first : _additional![index - 1];
                        result = result.Attempt(entry,
                            static (in CallbackEntry e) => e.Callback(e.UserData));
                    }
                    lock (this) {
                        count = _count;
                        if (index != count) continue;
                        if (recordFailures && result.PrimaryError is { } primary) {
                            barrier.RecordFailure(primary);
                            foreach (var error in result.SecondaryErrors) barrier.RecordFailure(error);
                        }
                        EndInvocation();
                        return result;
                    }
                }
            }
            catch {
                lock (this) EndInvocation();
                throw;
            }
        }

        private void EndInvocation()
        {
            _first = default;
            if (_count > 1) Array.Clear(_additional!, 0, _count - 1);
            _count = 0;
            _invokingThread = 0;
            _completion?.SetResult();
            _completion = null;
        }
    }

#if BROWSER
    private int _remaining;
    public int ParticipantCount => Volatile.Read(ref _remaining);
#else
    public Barrier Raw { get; } = new(0);
    public int ParticipantCount => Raw.ParticipantCount;
#endif

    public Exception? Exception => _exception;

    private Exception? _exception;
    private List<Exception>? _secondaryFailures;
    private int _callbackCompletionRequested;
    private CallbackList? _callbacks;

    private static readonly DefaultObjectPool<RunnerBarrier> s_barrierPool
        = new(new PoolPolicy());

    private static readonly DefaultObjectPool<RunnerBarrier> s_recordingBarrierPool
        = new(new PoolPolicy(isRecording: true));

    public static RunnerBarrier Get() => s_barrierPool.Get();

    internal static RunnerBarrier GetForRecording()
    {
        var barrier = s_recordingBarrierPool.Get();
#if !BROWSER
        // Keep one caller participant throughout submission, even if workers finish early.
        barrier.Raw.AddParticipant();
#endif
        return barrier;
    }

    internal bool IsRecording { get; }

    internal RunnerBarrier(bool isRecording = false) => IsRecording = isRecording;

    public void AddCallback(Action<object?> callback, object? userData = null)
        => AddCallback(callback, userData, participantCount: 0);

    internal void AddCallback(Action<object?> callback, object? userData, int participantCount)
    {
        var callbacks = LazyInitializer.EnsureInitialized(ref _callbacks, static () => new CallbackList());
        callbacks.Add(this, new(callback, userData), participantCount);
    }

    public void AddParticipants(int count)
    {
#if BROWSER
        Interlocked.Add(ref _remaining, count);
#else
        Raw.AddParticipants(count);
#endif
    }

    public void RemoveParticipants(int count)
    {
#if BROWSER
        Interlocked.Add(ref _remaining, -count);
#else
        Raw.RemoveParticipants(count);
#endif
        FinishCallbacksIfIdle();
    }

    public void Signal() => RemoveParticipants(1);

    public void Throw(Exception e)
    {
        ArgumentNullException.ThrowIfNull(e);
        RecordFailure(e);
        RemoveParticipants(1);
    }

    private void RecordFailure(Exception e)
    {
        if (Interlocked.CompareExchange(ref _exception, e, null) == null) return;

        var failures = LazyInitializer.EnsureInitialized(ref _secondaryFailures);
        lock (failures) {
            failures.Add(e);
        }
    }

    public void Wait()
    {
#if BROWSER
        var spinner = new SpinWait();
 
        while (Volatile.Read(ref _remaining) > 0) {
            spinner.SpinOnce();
        }
#else
        AddParticipants(1);
        Raw.SignalAndWait();
#endif
        InvokeCallbacksAndThrow();
    }

    private void InvokeCallbacksAndThrow()
    {
        var result = _callbacks?.Invoke(this, recordFailures: false) ?? default;
        if (Exception is { } error) {
            result = Outcome<Exception>.Failure(error).Combine(result);
        }
        var secondaryFailures = _secondaryFailures?.ToArray();
        if (secondaryFailures != null) {
            throw new AggregateException(
                [result.PrimaryError!, .. secondaryFailures, .. result.SecondaryErrors]);
        }
        result.ThrowIfFailed();
    }

    internal void RequestCallbackCompletion()
    {
        Volatile.Write(ref _callbackCompletionRequested, 1);
        FinishCallbacksIfIdle();
    }

    private void FinishCallbacksIfIdle()
    {
        if (Volatile.Read(ref _callbackCompletionRequested) == 0 || ParticipantCount != 0
            || Interlocked.Exchange(ref _callbackCompletionRequested, 0) == 0) {
            return;
        }

        _callbacks?.Invoke(this, recordFailures: true);
    }

    public void WaitAndReturn()
    {
        try {
            Wait();
        }
        finally {
            if (!IsRecording) {
                s_barrierPool.Return(this);
            }
        }
    }

    internal void WaitAndReturnRecording()
    {
#if BROWSER
        const int callerParticipants = 0;
#else
        const int callerParticipants = 1;
#endif
        var spinner = new SpinWait();
        ThreadInterruptedException? interruption = null;
        try {
#if BROWSER
            while (ParticipantCount > callerParticipants) {
                spinner.SpinOnce();
            }
#else
            Raw.SignalAndWait();
#endif
        }
        catch (ThreadInterruptedException error) {
            interruption = error;
            // Drain every worker borrowing the caller's span before retiring this lease.
            while (ParticipantCount > callerParticipants) {
                try {
                    spinner.SpinOnce();
                }
                catch (ThreadInterruptedException) { }
            }
        }

        try {
            if (interruption == null) {
                InvokeCallbacksAndThrow();
            }
            else {
                Outcome<Exception>.Failure(interruption).Attempt(InvokeCallbacksAndThrow).ThrowFailure();
            }
        }
        finally {
            if (interruption == null) {
                s_recordingBarrierPool.Return(this);
            }
        }
    }
}

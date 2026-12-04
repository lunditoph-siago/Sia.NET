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
    private int _callbackCount;
    private int _callbackCompletionRequested;
    private CallbackEntry[]? _callbacks;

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
        var callbacks = LazyInitializer.EnsureInitialized(ref _callbacks, static () => new CallbackEntry[32]);
        lock (callbacks) {
            if (_callbackCount >= callbacks.Length) {
                throw new InvalidOperationException("RunnerBarrier can only have 32 callbacks");
            }
            if (participantCount != 0) {
                AddParticipants(participantCount);
            }
            callbacks[_callbackCount] = new(callback, userData);
            _callbackCount++;
        }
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
        var result = Exception is { } error ? Outcome<Exception>.Failure(error) : default;
        var secondaryFailures = _secondaryFailures?.ToArray();
        result = InvokeCallbacks(result);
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

        var result = InvokeCallbacks(default);
        if (result.PrimaryError is { } primary) {
            RecordFailure(primary);
            foreach (var error in result.SecondaryErrors) RecordFailure(error);
        }
    }

    private Outcome<Exception> InvokeCallbacks(Outcome<Exception> result)
    {
        if (_callbacks is not { } callbacks) return result;

        try {
            for (var i = 0; i != _callbackCount; ++i) {
                result = result.Attempt(callbacks[i],
                    static (in CallbackEntry entry) => entry.Callback(entry.UserData));
            }
        }
        finally {
            Array.Clear(callbacks, 0, _callbackCount);
            _callbackCount = 0;
        }
        return result;
    }

    public void WaitAndReturn()
    {
        try {
            Wait();
        }
        finally {
            s_barrierPool.Return(this);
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

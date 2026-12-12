using System.Diagnostics;

namespace Sia;

public sealed class ActorRuntime : IDisposable
{
    public static TimeSpan DefaultDisposeTimeout { get; } = TimeSpan.FromSeconds(5);

    public int WorkerCount { get; }
    public int BatchSize { get; }

    private readonly BlockingQueue<WorldActor> _ready = new();
    private readonly BlockingExecutor _blocking;
    private readonly object _gate = new();
    private readonly HashSet<WorldActor> _actors = [];
    private bool _disposing;

#if !BROWSER
    private readonly Task[] _workers;
    private int _waitingWorkers;
#endif

    public ActorRuntime(
        int workerCount = 0,
        int batchSize = 64,
        int blockingWorkerCount = 2)
    {
        WorkerCount = workerCount > 0
            ? workerCount
            : Math.Max(1, Environment.ProcessorCount - 1);
        BatchSize = Math.Max(1, batchSize);
        _blocking = new BlockingExecutor(
            Math.Max(1, blockingWorkerCount));

#if BROWSER
        // Browser drainers are spawned per schedule below.
#else
        _workers = new Task[WorkerCount];
        for (var i = 0; i < _workers.Length; i++) {
            _workers[i] = WorldActor.StartWorker(RunWorker, TaskCreationOptions.LongRunning);
        }
#endif
    }

    public WorldActor CreateActor(World world)
    {
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposing, this);
            var actor = new WorldActor(world, this);
            _actors.Add(actor);
            return actor;
        }
    }

    internal void Schedule(WorldActor actor)
    {
        _ready.Enqueue(actor);

#if BROWSER
        _ = WorldActor.StartWorker(() => {
            if (_ready.TryDequeue(out var ready)) {
                ready.ProcessBatch();
            }
        }, TaskCreationOptions.DenyChildAttach);
#endif
    }

    internal void OnActorCompleted(WorldActor actor)
    {
        lock (_gate) {
            _actors.Remove(actor);
            if (_disposing && _actors.Count == 0) {
                CompleteWorkers();
            }
        }
    }

    private void CompleteWorkers()
    {
        _ready.Complete();
#if !BROWSER
        _blocking.Complete();
#endif
    }

    internal void ExecuteBlocking(
        WorldActor actor,
        IBlockingWorldMessage message,
        WorldContext context)
        => _blocking.Post(() => {
            var previous = WorldActor.s_blockingActor;
            WorldActor.s_blockingActor = actor;
            try {
                message.ExecuteBlocking(context);
            }
            catch (Exception error) {
                actor.ResumeFromSuspension(error);
                return;
            }
            finally {
                WorldActor.s_blockingActor = previous;
            }
            actor.ResumeFromSuspension();
        });

#if !BROWSER
    internal bool WaitForActorCompletion(
        WorldActor.BlockingExecution execution, WorldActor target, ManualResetEventSlim completion, int timeout, bool complete)
        => _blocking.WaitForActorCompletion(execution, target, completion, timeout, complete);

    internal bool TryEnterWorkerWait()
    {
        lock (_gate) {
            if (_waitingWorkers == WorkerCount - 1) return false;
            _waitingWorkers++;
            return true;
        }
    }

    internal void ExitWorkerWait()
    {
        lock (_gate) {
            _waitingWorkers--;
        }
    }

    private void RunWorker()
    {
        while (_ready.Dequeue(out var actor)) {
            actor.ProcessBatch();
        }
    }
#endif

    public void Dispose()
        => Dispose(DefaultDisposeTimeout);

    public void Dispose(TimeSpan timeout)
    {
        if (WorldActor.BlocksShutdownWait(this, null, out _)) {
            throw new InvalidOperationException("An actor cannot dispose its own runtime.");
        }
        if (timeout != Timeout.InfiniteTimeSpan
            && (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)) {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

#if !BROWSER
        var started = Stopwatch.GetTimestamp();
#endif
        WorldActor[]? actors = null;
        lock (_gate) {
            if (!_disposing) {
                _disposing = true;
                if (_actors.Count == 0) {
                    CompleteWorkers();
                }
                else {
                    actors = [.. _actors];
                }
            }
        }

        if (actors is not null) {
            foreach (var actor in actors) {
                actor.Complete();
            }
        }

#if !BROWSER
        if (!Task.WaitAll(_workers, Remaining())) {
            throw new TimeoutException(
                $"ActorRuntime workers did not stop within {timeout}.");
        }
        _blocking.WaitForCompletion(Remaining());

        TimeSpan Remaining()
        {
            if (timeout == Timeout.InfiniteTimeSpan) return timeout;
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
#endif

        GC.SuppressFinalize(this);
    }

    private sealed class BlockingExecutor
    {
#if !BROWSER
        private readonly BlockingQueue<Action> _work = new();
        private readonly Lock _waitGate = new();
        private readonly List<(WorldActor.BlockingExecution Execution, ManualResetEventSlim Interrupt)> _waits = [];
        private readonly HashSet<WorldActor> _waitingActors = [];
        private ManualResetEventSlim? _idleInterrupt;
        private readonly Task[] _workers;
#endif

        public BlockingExecutor(int workerCount)
        {
#if BROWSER
            // Browser blocking work is posted to the thread pool below.
#else
            _workers = new Task[workerCount];
            for (var i = 0; i < _workers.Length; i++) {
                _workers[i] = WorldActor.StartWorker(RunWorker, TaskCreationOptions.LongRunning);
            }
#endif
        }

        public void Post(Action action)
        {
#if BROWSER
            _ = WorldActor.StartWorker(action, TaskCreationOptions.DenyChildAttach);
#else
            lock (_waitGate) {
                _work.Enqueue(action);
                InterruptWaitsIfSaturated();
            }
#endif
        }

#if !BROWSER
        private void InterruptWaitsIfSaturated(WorldActor? source = null)
        {
            if (_waits.Count < _workers.Length || !_work.TryPeek(out _)) return;
            foreach (var wait in _waits) {
                if (wait.Execution.IsActive) {
                    source ??= wait.Execution.Actor;
                    _waitingActors.Add(wait.Execution.Actor);
                }
            }
            var saturated = _waitingActors.Count == _workers.Length;
            _waitingActors.Clear();
            if (!saturated) return;
            foreach (var wait in _waits) {
                if (ReferenceEquals(wait.Execution.Actor, source) && wait.Execution.IsActive) {
                    wait.Interrupt.Set();
                }
            }
        }

        public bool WaitForActorCompletion(
            WorldActor.BlockingExecution execution, WorldActor target, ManualResetEventSlim completion, int timeout, bool complete)
        {
            ManualResetEventSlim interrupt;
            bool rejected;
            lock (_waitGate) {
                if (target.IsCompleted) return true;
                interrupt = _idleInterrupt ?? new(false);
                _idleInterrupt = null;
                _waits.Add((execution, interrupt));
                InterruptWaitsIfSaturated(execution.Actor);
                rejected = interrupt.IsSet && execution.IsActive && !target.IsCompleted;
            }
            try {
                if (rejected) {
                    throw new InvalidOperationException("Waiting would leave no blocking worker to process queued messages.");
                }
                if (complete) target.Complete();
                if (target.IsCompleted) return true;
                var result = WaitHandle.WaitAny([completion.WaitHandle, interrupt.WaitHandle], timeout);
                if (result == WaitHandle.WaitTimeout) return false;
                if (result == 0 || target.IsCompleted) return true;
                throw new InvalidOperationException("A blocking worker is needed to process queued messages.");
            }
            finally {
                lock (_waitGate) {
                    _waits.Remove((execution, interrupt));
                    if (_idleInterrupt is null && !_work.IsCompleted) {
                        if (interrupt.IsSet) interrupt.Reset();
                        _idleInterrupt = interrupt;
                    }
                    else {
                        interrupt.Dispose();
                    }
                }
            }
        }

        private void RunWorker()
        {
            while (_work.Dequeue(out var action)) {
                action();
            }
        }

        public void Complete()
        {
            lock (_waitGate) {
                _work.Complete();
                _idleInterrupt?.Dispose();
                _idleInterrupt = null;
            }
        }

        public void WaitForCompletion(TimeSpan timeout)
        {
            if (!Task.WaitAll(_workers, timeout)) {
                throw new TimeoutException(
                    $"ActorRuntime blocking workers did not stop within {timeout}.");
            }
        }
#endif
    }
}

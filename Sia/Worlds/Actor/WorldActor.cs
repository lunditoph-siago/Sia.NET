namespace Sia;

public sealed class WorldActor : IDisposable
{
    [ThreadStatic]
    private static WorldActor? s_current;

    [ThreadStatic]
    internal static WorldActor? s_blockingActor;

    [ThreadStatic]
    private static ActorRuntime? s_workerRuntime;

    [ThreadStatic]
    private static Stack<(WorldActor Actor, bool HoldsWorker)>? s_enclosingActors;

    internal bool TryRunCleanup<TState>(in TState state, InAction<TState> callback)
        where TState : notnull
    {
        var cleanup = new CleanupScope(this);
        if (!cleanup.Acquired) return false;
        var result = Outcome<Exception>.Success.Attempt(state, callback);
        cleanup.Finish(result).ThrowIfFailed();
        return true;
    }

    internal readonly ref struct CleanupScope
    {
        private readonly WorldActor? _actor;

        public bool Acquired => _actor != null;

        public CleanupScope(WorldActor? actor)
        {
            if (actor is null || actor.IsOwnerThread) return;
            if (!actor.IsCompleted ||
                Interlocked.CompareExchange(ref actor._ownerThreadId, Environment.CurrentManagedThreadId, 0) != 0) {
                throw new InvalidOperationException("The actor is still running or another thread is cleaning up.");
            }
            _actor = actor;
        }

        public Outcome<Exception> Finish(Outcome<Exception> result)
            => _actor?.FinishCleanup(result) ?? result;
    }

    private readonly ref struct ExecutionScope
    {
        private readonly WorldActor? _previousActor;
        private readonly bool _pushedEnclosingActor;

        public ExecutionScope(WorldActor actor)
        {
            _previousActor = s_current;
            var enclosing = _previousActor ?? s_blockingActor;
            if (enclosing is not null && !ReferenceEquals(enclosing, actor)) {
                _pushedEnclosingActor = true;
                var holdsWorker = s_workerRuntime is not null && ReferenceEquals(enclosing._runtime, s_workerRuntime);
                (s_enclosingActors ??= new()).Push((enclosing, holdsWorker));
            }
            s_current = actor;
        }

        public void Dispose()
        {
            s_current = _previousActor;
            if (_pushedEnclosingActor) s_enclosingActors!.Pop();
        }
    }

    private sealed class AsyncExecution(
        WorldActor actor, AsyncExecution? previous,
        (WorldActor Actor, bool HoldsWorker)[]? enclosingActors)
    {
        public WorldActor Actor { get; } = actor;
        public AsyncExecution? Previous { get; } = previous;
        public (WorldActor Actor, bool HoldsWorker)[]? EnclosingActors { get; } = enclosingActors;
#if !BROWSER
        public WorldActor? BlockingActor { get; } = actor._runtime is null ? s_blockingActor : null;
#endif
        public Task? Completion;

        public bool IsActive => Volatile.Read(ref Completion)?.IsCompleted != true;
    }

    private static readonly AsyncLocal<AsyncExecution?> s_asyncExecution = new();

#if !BROWSER
    internal readonly struct BlockingExecution
    {
        public WorldActor Actor { get; }
        public bool IsActive => _asyncExecution?.IsActive != false;

        private readonly AsyncExecution? _asyncExecution;

        private BlockingExecution(WorldActor actor, AsyncExecution? asyncExecution)
        {
            Actor = actor;
            _asyncExecution = asyncExecution;
        }

        public static BlockingExecution? FindCurrent(ActorRuntime runtime)
        {
            if (s_blockingActor is { } actor && ReferenceEquals(actor._runtime, runtime)) return new(actor, null);
            for (var execution = s_asyncExecution.Value; execution is not null; execution = execution.Previous) {
                if (execution.BlockingActor is { } enclosing && ReferenceEquals(enclosing._runtime, runtime)
                    && execution.IsActive) return new(enclosing, execution);
            }
            return null;
        }
    }
#endif

    internal static Task StartWorker(Action action, TaskCreationOptions options)
    {
        var previous = s_asyncExecution.Value;
        s_asyncExecution.Value = null;
        try {
            return Task.Factory.StartNew(action, CancellationToken.None, options, TaskScheduler.Default);
        }
        finally {
            s_asyncExecution.Value = previous;
        }
    }

    internal static bool BlocksShutdownWait(
        ActorRuntime? runtime, WorldActor? actor, out bool holdsRuntimeWorker)
    {
        var workerInUse = runtime is not null && ReferenceEquals(runtime, s_workerRuntime);
        bool Matches(WorldActor? candidate, bool holdsWorker = false)
        {
            if (candidate is null) return false;
            if (ReferenceEquals(candidate, actor)) return true;
            if (runtime is null || !ReferenceEquals(candidate._runtime, runtime)) return false;
            workerInUse |= holdsWorker;
            return actor is null;
        }

        holdsRuntimeWorker = false;
        if (Matches(s_current) || Matches(s_blockingActor)) {
            return true;
        }
        if (s_enclosingActors is { } enclosingActors) {
            foreach (var (enclosing, holdsWorker) in enclosingActors) {
                if (Matches(enclosing, holdsWorker)) return true;
            }
        }
        for (var execution = s_asyncExecution.Value; execution is not null; execution = execution.Previous) {
            if (!execution.IsActive) continue;
            if (Matches(execution.Actor)) return true;
            if (execution.EnclosingActors is { } actors) {
                foreach (var (enclosing, holdsWorker) in actors) {
                    if (Matches(enclosing, holdsWorker)) return true;
                }
            }
        }
        holdsRuntimeWorker = workerInUse;
        return false;
    }

    private readonly object _gate = new();
    private readonly BlockingQueue<IWorldMessage> _mailbox = new();
    private readonly ManualResetEventSlim _completion = new(false);
    private readonly ManualResetEventSlim _running = new(false);

    private readonly ActorRuntime? _runtime;

    private int _ownerThreadId;
    private int _completePosted;
    private int _completed;
    private int _completionSeen;
    private bool _scheduled;
    private Task? _pendingAsync;
#if !BROWSER
    private Action? _resumeAsync;
#endif
    private Exception? _failure;

    public World World { get; }
    public bool IsCompleted => Volatile.Read(ref _completed) != 0;
    public Exception? Failure => Volatile.Read(ref _failure);

    public bool IsOwnerThread
        => ReferenceEquals(s_current, this)
        || Environment.CurrentManagedThreadId == Volatile.Read(ref _ownerThreadId);

    public WorldActor(World world)
        : this(world, null) {}

    internal WorldActor(World world, ActorRuntime? runtime)
    {
        World = world;
        _runtime = runtime;
        world.BindActor(this);
    }

    public void Post(IWorldMessage message)
    {
        lock (_gate) {
            if (IsCompleted || Failure != null || (Volatile.Read(ref _completePosted) != 0 && !IsOwnerThread)) {
                throw new ObjectDisposedException(nameof(WorldActor));
            }
            if (ReferenceEquals(message, CompleteMessage.Instance)) {
                _completePosted = 1;
            }
            _mailbox.Enqueue(message);
            TryScheduleUnderLock();
        }
    }

    internal void PostCleanup(IWorldMessage cleanup)
    {
        lock (_gate) {
            _mailbox.Enqueue(cleanup);
            if (!IsCompleted) {
                if (Failure == null) TryScheduleUnderLock();
                return;
            }
            if (Interlocked.CompareExchange(ref _ownerThreadId, Environment.CurrentManagedThreadId, 0) != 0) return;
        }
        FinishCleanup(Outcome<Exception>.Success).ThrowIfFailed();
    }

    private Outcome<Exception> FinishCleanup(Outcome<Exception> result)
    {
        while (true) {
            IWorldMessage? message;
            lock (_gate) {
                if (!_mailbox.TryDequeue(out message)) {
                    Volatile.Write(ref _ownerThreadId, 0);
                    return result;
                }
            }
            result = result.Attempt((message, World), static (in item) => item.message.Execute(new WorldContext(item.World)));
        }
    }

    public void Post(in CommandRequest request)
        => Post(new CommandMessage(request));

    public void Post<TEvent>(Entity target, in TEvent e)
        where TEvent : IEvent
        => Post(new EventMessage<TEvent>(target, e));

    public void PostTick(SystemStage stage)
        => Post(new TickMessage(stage));

    public void PostTickSchedule(Scheduler scheduler, ScheduleLabel? label = null)
        => Post(new SchedulerTickMessage(scheduler, label));

    public void Complete()
    {
        lock (_gate) {
            if (Volatile.Read(ref _completePosted) != 0
                || Volatile.Read(ref _completed) != 0) {
                return;
            }
            _completePosted = 1;
            _mailbox.Enqueue(CompleteMessage.Instance);
            TryScheduleUnderLock();
        }
    }

    public void Run(CancellationToken cancellation = default)
    {
        if (_runtime is not null) {
            throw new InvalidOperationException("A pooled world actor runs on its runtime workers.");
        }
        lock (_gate) {
            ObjectDisposedException.ThrowIf(IsCompleted, this);
            if (_ownerThreadId != 0) {
                throw new InvalidOperationException("The world actor is already running.");
            }
            Volatile.Write(ref _ownerThreadId, Environment.CurrentManagedThreadId);
        }

        _running.Set();
        using var execution = new ExecutionScope(this);

        var context = new WorldContext(World, cancellation);
        var completionSeen = false;
        Exception failure;

        try {
            while (true) {
                if (!_mailbox.TryDequeue(out var message)) {
                    if (completionSeen) {
                        lock (_gate) {
                            if (_mailbox.TryPeek(out _)) continue;
                            CompleteUnderLock();
                        }
                        return;
                    }
                    if (!_mailbox.Dequeue(out message)) continue;
                }

                if (ReferenceEquals(message, CompleteMessage.Instance)) {
                    completionSeen = true;
                    continue;
                }

                if (message is IAsyncWorldMessage asyncMessage) {
                    var task = ExecuteAsync(asyncMessage, context);
                    try {
                        task.GetAwaiter().GetResult();
                    }
                    catch (Exception error) {
                        failure = task.Exception is { InnerExceptions.Count: > 1 } errors ? errors : error;
                        break;
                    }
                }
                else if (message is IBlockingWorldMessage blockingMessage) {
                    blockingMessage.ExecuteBlocking(context);
                }
                else {
                    message!.Execute(context);
                }
            }
        }
        catch (Exception error) {
            failure = error;
        }
        Fail(failure);
    }

    internal void ProcessBatch()
    {
        var runtime = _runtime!;
        var context = new WorldContext(World);
        using var execution = new ExecutionScope(this);
        var previousWorkerRuntime = s_workerRuntime;
        s_workerRuntime = runtime;
        if (!_running.IsSet) _running.Set();

        try {
            for (var i = 0; i < runtime.BatchSize; i++) {
                if (!_mailbox.TryDequeue(out var message)) {
                    break;
                }

                if (ReferenceEquals(message, CompleteMessage.Instance)) {
                    Volatile.Write(ref _completionSeen, 1);
                    continue;
                }

                if (message is IAsyncWorldMessage asyncMessage) {
                    try {
                        var task = _pendingAsync = ExecuteAsync(asyncMessage, context);
                        if (task.IsCompleted) {
                            ResumeAsync();
                        }
                        else {
#if BROWSER
                            _ = task.ContinueWith(static (_, state) => ((WorldActor)state!).ResumeAsync(),
                                this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default);
#else
                            task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_resumeAsync ??= ResumeAsync);
#endif
                        }
                    }
                    catch (Exception error) {
                        _pendingAsync = null;
                        ResumeFromSuspension(error);
                    }
                    return;
                }

                if (message is IBlockingWorldMessage blockingMessage) {
                    try {
                        runtime.ExecuteBlocking(this, blockingMessage, context);
                    }
                    catch (Exception error) {
                        ResumeFromSuspension(error);
                    }
                    return;
                }

                try {
                    message!.Execute(context);
                }
                catch (Exception error) {
                    Fail(error);
                    return;
                }
            }

            lock (_gate) {
                ContinueOrCompleteUnderLock();
            }
        }
        finally {
            s_workerRuntime = previousWorkerRuntime;
        }
    }

    private Task ExecuteAsync(IAsyncWorldMessage message, in WorldContext context)
    {
        var previous = s_asyncExecution.Value;
        var enclosingActors = s_enclosingActors is { Count: > 0 } actors ? actors.ToArray() : null;
        var execution = new AsyncExecution(this, previous, enclosingActors);
        s_asyncExecution.Value = execution;
        Task? completion = null;
        try {
            return completion = message.ExecuteAsync(context);
        }
        finally {
            Volatile.Write(ref execution.Completion, completion ?? Task.CompletedTask);
            s_asyncExecution.Value = previous;
        }
    }

    private void ResumeAsync()
    {
        var task = _pendingAsync!;
        _pendingAsync = null;
        var error = task.Exception;
        ResumeFromSuspension(task.IsCanceled
            ? new TaskCanceledException(task)
            : error is { InnerExceptions.Count: 1 } ? error.InnerException : error);
    }

    internal void ResumeFromSuspension(Exception? error = null)
    {
        if (error != null) {
            Fail(error);
            return;
        }
        lock (_gate) {
            ContinueOrCompleteUnderLock();
        }
    }

    private void ContinueOrCompleteUnderLock()
    {
        if (_mailbox.TryPeek(out _)) {
            ScheduleUnderLock();
        }
        else {
            _scheduled = false;
            if (Volatile.Read(ref _completionSeen) != 0) {
                CompleteUnderLock();
            }
        }
    }

    private void Fail(Exception error)
    {
        lock (_gate) {
            Volatile.Write(ref _failure, error);
            _completePosted = 1;
            _scheduled = false;
        }

        using var execution = new ExecutionScope(this);
        var result = Outcome<Exception>.Failure(error);
        while (true) {
            IWorldMessage? message;
            lock (_gate) {
                if (!_mailbox.TryDequeue(out message)) {
                    if (!result.SecondaryErrors.IsDefaultOrEmpty) {
                        Volatile.Write(ref _failure, new AggregateException([error, ..result.SecondaryErrors]));
                    }
                    CompleteUnderLock();
                    return;
                }
            }
            result = result.Attempt((message, error), static (in entry) => entry.message.Reject(entry.error));
        }
    }

    private void TryScheduleUnderLock()
    {
        if (_runtime != null
            && !_scheduled
            && Volatile.Read(ref _completed) == 0) {
            ScheduleUnderLock();
        }
    }

    private void ScheduleUnderLock()
    {
        _scheduled = true;
        _runtime!.Schedule(this);
    }

    private void CompleteUnderLock()
    {
        if (Volatile.Read(ref _completed) != 0) {
            return;
        }
        Volatile.Write(ref _ownerThreadId, 0);
        Volatile.Write(ref _completed, 1);
        _completion.Set();
        _runtime?.OnActorCompleted(this);
    }

    public bool WaitUntilRunning(TimeSpan timeout)
        => _running.WaitHandle.WaitOne(ToTimeout(timeout));

    public bool WaitForCompletion(TimeSpan timeout)
        => WaitForCompletion(ToTimeout(timeout), complete: false);

    internal const string SelfWaitMessage = "An actor cannot wait for its own completion.";

    internal bool BlocksCompletion(out bool holdsRuntimeWorker)
    {
        holdsRuntimeWorker = false;
        return !IsCompleted && (IsOwnerThread || BlocksShutdownWait(_runtime, this, out holdsRuntimeWorker));
    }

    private bool WaitForCompletion(int timeout, bool complete)
    {
        var canBlock = timeout > 0 || timeout == Timeout.Infinite;
        var holdsRuntimeWorker = false;
        if ((complete || canBlock) && BlocksCompletion(out holdsRuntimeWorker)) {
            throw new InvalidOperationException(SelfWaitMessage);
        }

#if !BROWSER
        if (canBlock && !IsCompleted && _runtime is { } blockingRuntime
            && BlockingExecution.FindCurrent(blockingRuntime) is { } execution) {
            return blockingRuntime.WaitForActorCompletion(execution, this, _completion, timeout, complete);
        }
        var runtime = holdsRuntimeWorker && canBlock && !IsCompleted ? _runtime : null;
        if (runtime is not null && !runtime.TryEnterWorkerWait()) {
            if (!IsCompleted) {
                throw new InvalidOperationException("Waiting would leave no runtime worker to complete the actor.");
            }
            runtime = null;
        }

        try {
#endif
            if (complete) Complete();
            return _completion.WaitHandle.WaitOne(timeout);
#if !BROWSER
        }
        finally {
            runtime?.ExitWorkerWait();
        }
#endif
    }

    private static int ToTimeout(TimeSpan timeout)
        => timeout.TotalMilliseconds >= int.MaxValue
            ? Timeout.Infinite
            : (int)timeout.TotalMilliseconds;

    public void ThrowIfFailed()
    {
        if (Failure is { } failure) {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(failure).Throw();
        }
    }

    public void Dispose()
    {
        Complete();
        GC.SuppressFinalize(this);
    }

    internal void Drain(TimeSpan timeout)
    {
        if (!WaitForCompletion(ToTimeout(timeout), complete: true)) {
            throw new TimeoutException(
                $"WorldActor did not drain within {timeout}.");
        }
    }

    public void CompleteAndDispose(TimeSpan timeout)
    {
        Drain(timeout);
        Outcome<Exception>.Success.Attempt(ThrowIfFailed).Attempt(World.Dispose).ThrowIfFailed();
    }
}

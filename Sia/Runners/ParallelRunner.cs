using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;

namespace Sia;

public class ParallelRunner : IRunner
{
    private abstract class JobBase : IJob, IResettable
    {
        public RunnerBarrier? Barrier { get; set; } = null;

        public abstract void Invoke();

        public virtual bool TryReset()
        {
            Barrier = null!;
            return true;
        }
    }

    private abstract class GroupJobBase : JobBase
    {
        public (int, int) Range { get; set; }

        protected void FinishJob() => Barrier?.Signal();
    }

    private class ActionJob : JobBase
    {
        public Action Action = default!;

        public override void Invoke()
        {
            Action();
            Barrier?.Signal();
            s_actionJobPool.Return(this);
        }

        public override bool TryReset()
        {
            Action = default!;
            return base.TryReset();
        }
    }

    private class ActionJob<TData> : JobBase
    {
        public InAction<TData> Action = default!;
        public TData Data = default!;

        public override void Invoke()
        {
            Action(Data);
            Barrier?.Signal();

            if (s_genericActionJobPools.TryGetValue(typeof(TData), out var raw)) {
                var pool = Unsafe.As<ObjectPool<ActionJob<TData>>>(raw);
                pool.Return(this);
            }
        }

        public override bool TryReset()
        {
            Action = default!;
            Data = default!;
            return base.TryReset();
        }
    }

    private class GroupActionJob : GroupJobBase
    {
        public GroupAction Action = default!;

        public override void Invoke()
        {
            Action(Range);
            FinishJob();
        }

        public override bool TryReset()
        {
            Action = default!;
            return base.TryReset();
        }
    }

    private class GroupActionJob<TData> : GroupJobBase
    {
        public TData Data = default!;
        public GroupAction<TData> Action = default!;

        public override void Invoke()
        {
            Action(Data, Range);
            FinishJob();
        }

        public override bool TryReset()
        {
            Data = default!;
            Action = null!;
            return base.TryReset();
        }
    }

    private class JobArrayPolicy<TJob>(ParallelRunner runner) : IPooledObjectPolicy<TJob[]>
        where TJob : JobBase, new()
    {
        public TJob[] Create()
        {
            var arr = new TJob[runner.DegreeOfParallelism];
            foreach (ref var entry in arr.AsSpan()) {
                entry = new();
            }
            return arr;
        }

        public bool Return(TJob[] arr)
        {
            foreach (ref var entry in arr.AsSpan()) {
                entry.TryReset();
            }
            return true;
        }
    }

    private sealed class JobArrayPool<TJob> where TJob : JobBase, new()
    {
        private readonly DefaultObjectPool<TJob[]> _pool;
        public readonly Action<object?> Return;

        public JobArrayPool(ParallelRunner runner)
        {
            _pool = new(new JobArrayPolicy<TJob>(runner));
            Return = jobs => _pool.Return((TJob[])jobs!);
        }

        public TJob[] Get() => _pool.Get();
    }

    public static readonly ParallelRunner Default = new(Environment.ProcessorCount);

    public int DegreeOfParallelism { get; }
    internal bool IsCurrentWorker => ReferenceEquals(t_currentWorkerRunner, this);

    [ThreadStatic]
    private static ParallelRunner? t_currentWorkerRunner;

    private readonly BlockingQueue<IJob> _jobs = new();
    private readonly Lock _submissionLock = new();

    private readonly JobArrayPool<GroupActionJob> _groupActionJobArrPool;
    private readonly ConcurrentDictionary<Type, object> _genericGroupActionJobArrPools = [];

    private static readonly ObjectPool<ActionJob> s_actionJobPool = ObjectPool.Create<ActionJob>();
    private static readonly ConcurrentDictionary<Type, object> s_genericActionJobPools = [];

    public ParallelRunner(int degreeOfParallelism)
    {
        DegreeOfParallelism = degreeOfParallelism;
        _groupActionJobArrPool = new(this);

#if !BROWSER
        for (var i = 0; i < DegreeOfParallelism; ++i) {
            var workerId = i;
            Task.Factory.StartNew(
                () => RunWorkerThread(workerId, _jobs),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
#endif
    }

#if BROWSER
    private int _drainerIds;

    private void SpawnDrainers(int count)
    {
        for (var i = 0; i != count; ++i) {
            var workerId = Interlocked.Increment(ref _drainerIds) - 1;
            Task.Run(() => RunWorkerThread(workerId, _jobs));
        }
    }
#endif

    ~ParallelRunner()
    {
        _jobs.Complete();
    }

    protected virtual void RunWorkerThread(int id, BlockingQueue<IJob> jobs)
    {
        Thread.CurrentThread.Name = "ParallelRunner Worker " + id;
        var previousRunner = t_currentWorkerRunner;
        t_currentWorkerRunner = this;

        try {
            while (jobs.Dequeue(out var job)) {
                try {
                    job.Invoke();
                }
                catch (Exception e) {
                    var barrier = job.Barrier;
                    if (barrier != null) {
                        barrier.Throw(e);
                    }
                    else {
                        Console.Error.WriteLine($"[{GetType()}] Uncaught exception: " + e);
                    }
                }
            }
        }
        finally {
            t_currentWorkerRunner = previousRunner;
        }
    }

    private bool IsRecordingOnCurrentWorker(RunnerBarrier? barrier)
        => barrier is { IsRecording: true } && IsCurrentWorker;

    public void Run(Action action, RunnerBarrier? barrier = null)
    {
        if (IsRecordingOnCurrentWorker(barrier)) {
            action();
            return;
        }
        using var scope = _submissionLock.EnterScope();
        ObjectDisposedException.ThrowIf(_jobs.IsCompleted, this);
        var job = s_actionJobPool.Get();
        job.Action = action;

        if (barrier != null) {
            job.Barrier = barrier;
            barrier.AddParticipants(1);
        }

        _jobs.Enqueue(job);
#if BROWSER
        SpawnDrainers(1);
#endif
    }

    public void Run<TData>(in TData data, InAction<TData> action, RunnerBarrier? barrier = null)
    {
        if (IsRecordingOnCurrentWorker(barrier)) {
            action(data);
            return;
        }
        using var scope = _submissionLock.EnterScope();
        ObjectDisposedException.ThrowIf(_jobs.IsCompleted, this);
        if (!s_genericActionJobPools.TryGetValue(typeof(TData), out var poolRaw)) {
            poolRaw = s_genericActionJobPools.GetOrAdd(typeof(TData),
                static _ => ObjectPool.Create<ActionJob<TData>>());
        }

        var pool = Unsafe.As<ObjectPool<ActionJob<TData>>>(poolRaw);

        var job = pool.Get();
        job.Data = data;
        job.Action = action;

        if (barrier != null) {
            job.Barrier = barrier;
            barrier.AddParticipants(1);
        }

        _jobs.Enqueue(job);
#if BROWSER
        SpawnDrainers(1);
#endif
    }

    public void Run(int taskCount, GroupAction action, RunnerBarrier? barrier = null)
    {
        if (IsRecordingOnCurrentWorker(barrier)) {
            if (taskCount > 0) action((0, taskCount));
            return;
        }
        using var scope = _submissionLock.EnterScope();
        ObjectDisposedException.ThrowIf(_jobs.IsCompleted, this);
        if (taskCount <= 0) return;

        var degreeOfParallelism = Math.Min(taskCount, DegreeOfParallelism);
        var div = taskCount / degreeOfParallelism;
        var remaining = taskCount % degreeOfParallelism;
        var acc = 0;

        if (barrier != null) {
            var pool = _groupActionJobArrPool;
            var jobs = pool.Get();

            for (var i = 0; i != degreeOfParallelism; ++i) {
                var start = acc;
                acc += i < remaining ? div + 1 : div;

                var job = jobs[i];
                job.Barrier = barrier;
                job.Range = (start, acc);
                job.Action = action;
            }

            EnqueueGroup(pool, jobs, degreeOfParallelism, barrier);
        }
        else {
            for (var i = 0; i != degreeOfParallelism; ++i) {
                var start = acc;
                acc += i < remaining ? div + 1 : div;

                var job = new GroupActionJob {
                    Range = (start, acc),
                    Action = action
                };
                _jobs.Enqueue(job);
            }
        }
#if BROWSER
        SpawnDrainers(degreeOfParallelism);
#endif
    }

    public void Run<TData>(
        int taskCount, in TData data, GroupAction<TData> action, RunnerBarrier? barrier = null)
    {
        if (IsRecordingOnCurrentWorker(barrier)) {
            if (taskCount > 0) action(data, (0, taskCount));
            return;
        }
        using var scope = _submissionLock.EnterScope();
        ObjectDisposedException.ThrowIf(_jobs.IsCompleted, this);
        if (taskCount <= 0) return;

        var degreeOfParallelism = Math.Min(taskCount, DegreeOfParallelism);
        var div = taskCount / degreeOfParallelism;
        var remaining = taskCount % degreeOfParallelism;
        var acc = 0;

        if (barrier != null) {
            static object CreateJobArrayPool(ParallelRunner runner)
                => new JobArrayPool<GroupActionJob<TData>>(runner);

            if (!_genericGroupActionJobArrPools.TryGetValue(typeof(TData), out var poolRaw)) {
                poolRaw = _genericGroupActionJobArrPools.GetOrAdd(typeof(TData),
                    _ => CreateJobArrayPool(this));
            }

            var pool = (JobArrayPool<GroupActionJob<TData>>)poolRaw;
            var jobs = pool.Get();

            for (var i = 0; i != degreeOfParallelism; ++i) {
                var start = acc;
                acc += i < remaining ? div + 1 : div;

                var job = jobs[i];
                job.Range = (start, acc);
                job.Barrier = barrier;
                job.Data = data;
                job.Action = action;
            }
            EnqueueGroup(pool, jobs, degreeOfParallelism, barrier);
        }
        else {
            for (var i = 0; i != degreeOfParallelism; ++i) {
                var start = acc;
                acc += i < remaining ? div + 1 : div;

                var job = new GroupActionJob<TData> {
                    Range = (start, acc),
                    Data = data,
                    Action = action
                };
                _jobs.Enqueue(job);
            }
        }
#if BROWSER
        SpawnDrainers(degreeOfParallelism);
#endif
    }

    private void EnqueueGroup<TJob>(JobArrayPool<TJob> pool, TJob[] jobs, int count, RunnerBarrier barrier)
        where TJob : GroupJobBase, new()
    {
        try {
            barrier.AddCallback(pool.Return, jobs, participantCount: count);
        }
        catch {
            pool.Return(jobs);
            throw;
        }

        var published = 0;
        try {
            for (; published < count; published++) {
                _jobs.Enqueue(jobs[published]);
            }
        }
        catch {
            barrier.RemoveParticipants(count - published);
#if BROWSER
            SpawnDrainers(published);
#endif
            throw;
        }
    }

    public void Dispose()
    {
        lock (_submissionLock) {
            _jobs.Complete();
        }
        GC.SuppressFinalize(this);
    }
}

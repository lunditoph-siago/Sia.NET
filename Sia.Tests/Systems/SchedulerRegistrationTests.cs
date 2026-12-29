namespace Sia.Tests.Systems;

public class SchedulerRegistrationTests
{
    private sealed class Entry(
        string name,
        List<string> callbacks) : IScheduleEntry
    {
        public Action? OnTick { get; set; }

        public void Tick(WorldContext context)
        {
            callbacks.Add(name);
            OnTick?.Invoke();
        }
    }

    private sealed class Source(
        string name,
        List<string> callbacks) : IScheduleSource
    {
        public Action? BeginTick { get; set; }
        public Action? Detached { get; set; }
        public bool ThrowOnAttach { get; set; }
        public Exception? DetachError { get; set; }

        public void OnAttached(Scheduler scheduler)
        {
            if (ThrowOnAttach) {
                throw new InvalidOperationException($"{name}.attach");
            }
        }

        public void OnBeginTick()
        {
            callbacks.Add($"{name}.begin");
            BeginTick?.Invoke();
        }

        public void OnBeforeSchedule(ScheduleLabel label)
            => callbacks.Add($"{name}.before:{label.Name}");

        public void OnDetached(Scheduler scheduler)
        {
            Detached?.Invoke();
            if (DetachError is not null) {
                throw DetachError;
            }
        }
    }

    private sealed class LifecycleEntry(
        string name,
        List<string> callbacks,
        Exception? detachError = null) : IScheduleEntry
    {
        public void OnAttached(Scheduler scheduler, ScheduleLabel label)
            => callbacks.Add($"{name}.attached:{label.Name}");

        public void Tick(WorldContext context) => callbacks.Add($"{name}.tick");

        public void OnDetached(Scheduler scheduler, ScheduleLabel label)
        {
            callbacks.Add($"{name}.detached:{label.Name}");
            if (detachError is not null) {
                throw detachError;
            }
        }
    }

    [Fact]
    public void SourceSnapshotDelaysAdditionAndStopsRemovalImmediately()
    {
        var callbacks = new List<string>();
        using var world = new World();
        var scheduler = world.AddAddon(static () => new Scheduler());
        var transient = scheduler.RegisterEntry(
            new ScheduleLabel("transient"), new Entry("transient", callbacks));
        transient.Dispose();
        using var entry = scheduler.RegisterEntry(
            CoreSchedules.Update, new Entry("entry", callbacks));
        var first = new Source("first", callbacks);
        var removed = new Source("removed", callbacks);
        var added = new Source("added", callbacks);
        using var firstRegistration = scheduler.RegisterSource(first);
        using var removedRegistration = scheduler.RegisterSource(removed);
        ScheduleRegistration? addedRegistration = null;
        first.BeginTick = () => {
            first.BeginTick = null;
            removedRegistration.Dispose();
            addedRegistration = scheduler.RegisterSource(added);
        };

        scheduler.Tick();
        scheduler.Tick();

        Assert.Equal(
            [
                "first.begin",
                "first.before:Update",
                "entry",
                "first.begin",
                "added.begin",
                "first.before:Update",
                "added.before:Update",
                "entry"
            ],
            callbacks);
        Assert.False(removedRegistration.IsAttached);
        Assert.True(addedRegistration!.IsAttached);
        addedRegistration.Dispose();
    }

    [Fact]
    public void EntryRemovalIsImmediateAndReplacementStartsNextTick()
    {
        var callbacks = new List<string>();
        using var world = new World();
        var scheduler = world.AddAddon(static () => new Scheduler());
        var first = new Entry("first", callbacks);
        var second = new Entry("second", callbacks);
        var added = new Entry("added", callbacks);
        using var firstRegistration = scheduler.RegisterEntry(CoreSchedules.Update, first);
        using var secondRegistration = scheduler.RegisterEntry(CoreSchedules.Update, second);
        ScheduleRegistration? addedRegistration = null;
        first.OnTick = () => {
            first.OnTick = null;
            secondRegistration.Dispose();
            addedRegistration = scheduler.RegisterEntry(CoreSchedules.Update, added);
        };

        scheduler.Tick();
        scheduler.Tick();

        Assert.Equal(["first", "first", "added"], callbacks);
        Assert.False(secondRegistration.IsAttached);
        Assert.True(addedRegistration!.IsAttached);
        addedRegistration.Dispose();
    }

    [Fact]
    public void FailedAttachmentAllowsRetryAndPreservesTheSingleDetachError()
    {
        using var world = new World();
        var scheduler = world.AcquireAddon<Scheduler>();
        var error = new InvalidOperationException("source.detach");
        var callbacks = new List<string>();
        var source = new Source("source", callbacks) {
            ThrowOnAttach = true,
            DetachError = error
        };

        Assert.Throws<InvalidOperationException>(() => scheduler.RegisterSource(source));
        source.ThrowOnAttach = false;
        using var registration = scheduler.RegisterSource(source);
        Assert.True(registration.IsAttached);
        scheduler.Tick();
        Assert.Equal(["source.begin"], callbacks);

        Assert.Same(error, Assert.Throws<InvalidOperationException>(scheduler.Dispose));
        Assert.False(registration.IsAttached);
    }

    [Theory]
    [InlineData(nameof(World.RemoveAddon), false)]
    [InlineData(nameof(World.ClearAddons), false)]
    [InlineData(nameof(World.Dispose), false)]
    [InlineData(nameof(World.RemoveAddon), true)]
    [InlineData(nameof(World.ClearAddons), true)]
    [InlineData(nameof(World.Dispose), true)]
    public void RejectsWorldTeardownDuringConfiguration(string operation, bool registerAsInterface)
    {
        using var world = new World();
        var entity = world.Create();
        var exactScheduler = world.AcquireAddon<Scheduler>();
        var scheduler = registerAsInterface
            ? (Scheduler)world.AddAddon<IAddon>(static () => new Scheduler())
            : exactScheduler;
        Func<bool> remove = registerAsInterface ? world.RemoveAddon<IAddon> : world.RemoveAddon<Scheduler>;
        var callbacks = new List<string>();
        using var registration = scheduler.RegisterSource(new Source("source", callbacks));
        var label = new ScheduleLabel("guard");
        var removed = 0;
        world.OnAddonRemoved += _ => removed++;
        Action teardown = operation switch {
            nameof(World.RemoveAddon) => () => remove(),
            nameof(World.ClearAddons) => world.ClearAddons,
            nameof(World.Dispose) => world.Dispose,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        Assert.Throws<InvalidOperationException>(() => scheduler.ConfigureSchedule(label, schedule => {
            teardown();
            return schedule;
        }));

        Assert.Same(scheduler, registerAsInterface ? world.GetAddon<IAddon>() : world.GetAddon<Scheduler>());
        Assert.False(scheduler.IsDisposed);
        Assert.False(world.IsDisposed);
        Assert.True(entity.IsValid);
        Assert.True(registration.IsAttached);
        Assert.Null(scheduler.TryGet(label));
        Assert.Equal(0, removed);

        scheduler.ConfigureSchedule(label, static schedule => schedule.AsManual());
        Assert.True(remove());
        Assert.True(scheduler.IsDisposed);
        Assert.False(registration.IsAttached);
        Assert.Equal(1, removed);
    }

    [Fact]
    public void DisposeDetachesAllParticipantsAndAggregatesFailures()
    {
        var callbacks = new List<string>();
        var firstError = new InvalidOperationException("entry.detach");
        var secondError = new ArgumentException("source.detach");
        using var world = new World();
        var scheduler = world.AddAddon(static () => new Scheduler());
        var entry = scheduler.RegisterEntry(
            CoreSchedules.Update,
            new LifecycleEntry("entry", callbacks, firstError));
        var failingSource = scheduler.RegisterSource(
            new Source("source", callbacks) {
                DetachError = secondError,
                Detached = () => callbacks.Add("source.detached")
            });
        var successfulSource = scheduler.RegisterSource(
            new Source("last", callbacks) {
                Detached = () => callbacks.Add("last.detached")
            });

        var exception = Assert.Throws<AggregateException>(scheduler.Dispose);

        Assert.Equal([firstError, secondError], exception.InnerExceptions);
        Assert.Equal(
            [
                "entry.attached:Update",
                "entry.detached:Update",
                "source.detached",
                "last.detached"
            ],
            callbacks);
        Assert.False(entry.IsAttached);
        Assert.False(failingSource.IsAttached);
        Assert.False(successfulSource.IsAttached);
        entry.Dispose();
        failingSource.Dispose();
        successfulSource.Dispose();
    }
}

using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Sia;

public sealed partial class SystemStage : ISystemScheduleEntry, IDisposable
{
    public readonly record struct Entry(
        ISystem System, Action<WorldContext>? Action, IDisposable? Disposable);

    private sealed class CompositeDisposable(params IDisposable[] disposables)
        : IDisposable
    {
        private IDisposable[]? _disposables = disposables;

        public int Count => Volatile.Read(ref _disposables)?.Length ?? 0;

        public void Dispose()
        {
            var owned = Interlocked.Exchange(ref _disposables, null);
            var result = Outcome<Exception>.Success;
            for (var i = (owned?.Length ?? 0) - 1; i >= 0; i--) {
                var disposable = owned![i];
                result = result.Attempt(disposable, static (in resource) => resource.Dispose());
            }
            result.ThrowIfFailed();
        }
    }

    public World World { get; }
    public ImmutableArray<Entry> Entries { get; }
    public bool IsDisposed { get; private set; }

    private readonly Action<WorldContext>? _combinedAction;
    private readonly ExecutionPlan _plan;
    private bool _executionInProgress;
    private bool _disposalRequested;

    public SystemStage(World world, ExecutionPlan plan)
    {
        World = world;
        _plan = plan;
        var entries = ImmutableArray.CreateBuilder<Entry>(plan.Entries.Length);
        try {
            foreach (var entry in plan.Entries) {
                var system = entry.Creator();
                var action = CreateSystemAction(
                    world, system, out var disposable);
                entries.Add(new(system, action, disposable));
            }
        }
        catch (Exception compilationError) {
            DisposeResources(entries, Outcome<Exception>.Failure(compilationError))
                .ThrowFailure();
        }

        Entries = entries.MoveToImmutable();
        _combinedAction = ComposeActions(Entries);

        for (var i = 0; i < Entries.Length; i++) {
            try {
                var system = Entries[i].System;
                if (system is ExtractSystemBase extract) {
                    extract.InitializeForStage(world);
                }
                else {
                    system.Initialize(world);
                }
            }
            catch (Exception initializationError) {
                DisposeInitialized(i, initializationError);
            }
        }
    }

    int ISystemScheduleEntry.Version => 0;
    ExecutionPlan? ISystemScheduleEntry.Plan => _plan;

    void ISystemScheduleEntry.TickSystem(int index, WorldContext context)
        => Execute(context, applyCommands: false, systemIndex: index);

    public void Dispose()
        => Dispose(deferWhileExecuting: false);

    internal void Dispose(bool deferWhileExecuting)
    {
        if (IsDisposed) {
            return;
        }
        if (_executionInProgress) {
            if (!deferWhileExecuting) {
                throw new InvalidOperationException("Cannot dispose a system stage while it is executing.");
            }
            _disposalRequested = true;
            return;
        }
        DisposeInitialized(Entries.Length);
    }

    public void Tick(CancellationToken cancellation = default)
        => Execute(new WorldContext(World, cancellation), applyCommands: true);

    private void Execute(WorldContext context, bool applyCommands, int? systemIndex = null)
    {
        var world = World;
        world.EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ObjectDisposedException.ThrowIf(world.IsDisposed, world);
        if (_executionInProgress) {
            throw new InvalidOperationException("The system stage is already executing.");
        }
        _executionInProgress = true;

        Exception? executionError = null;
        try {
            var action = systemIndex is { } index ? Entries[index].Action : _combinedAction;
            action?.Invoke(context);
            if (applyCommands) {
                world.Commands.Apply(world);
            }
        }
        catch (Exception error) {
            executionError = error;
            throw;
        }
        finally {
            _executionInProgress = false;
            if (_disposalRequested) DisposeInitialized(Entries.Length, executionError);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DisposeInitialized(int initializedCount, Exception? error = null)
    {
        _disposalRequested = false;
        IsDisposed = true;
        var world = World;
        var entries = Entries;
        var result = error is null
            ? Outcome<Exception>.Success
            : Outcome<Exception>.Failure(error);
        for (var i = initializedCount - 1; i >= 0; i--) {
            var system = entries[i].System;
            result = result.Attempt((system, world),
                static (in state) => state.system.Uninitialize(state.world));
        }
        DisposeResources(entries, result).ThrowIfFailed();
    }

    private static Outcome<Exception> DisposeResources<TEntries>(
        TEntries entries,
        Outcome<Exception> result)
        where TEntries : IReadOnlyList<Entry>
    {
        for (var i = entries.Count - 1; i >= 0; i--) {
            if (entries[i].Disposable is { } disposable) {
                result = result.Attempt(disposable, static (in resource) => resource.Dispose());
            }
        }
        return result;
    }

    private static Action<WorldContext>? ComposeActions(ImmutableArray<Entry> entries)
    {
        if (entries.Length > 1) {
            var actions = entries
                .Where(static entry => entry.Action != null)
                .Select(static entry => entry.Action!)
                .ToArray();

            return actions.Length switch {
                0 => null,
                1 => actions[0],
                _ => context => {
                    foreach (var action in actions) {
                        action(context);
                    }
                }
            };
        }
        return entries.IsEmpty ? null : entries[0].Action;
    }

    private static Action<WorldContext>? CreateSystemAction(World world, ISystem system, out IDisposable? disposable)
    {
        var matcher = system.Matcher;
        var children = system.Children;

        if (matcher == null || matcher == Matchers.None) {
            if (children == null) {
                disposable = null;
                return null;
            }
            else {
                var childrenStage = children.CreateStage(world);
                disposable = childrenStage;
                return context => childrenStage.Execute(context, applyCommands: false);
            }
        }

        var trigger = system.Trigger;
        var filter = system.Filter;
        var dispatcher = world.Dispatcher;

        Action<WorldContext>? selfAction;
        IDisposable? selfDisposable;

        if (trigger == null && filter == null) {
            if (matcher == Matchers.Any) {
                selfDisposable = null;
                selfAction = context => system.Execute(context, world);
            }
            else {
                var query = world.Query(matcher);
                selfDisposable = null;
                selfAction = context => system.Execute(context, query);
            }
        }
        else {
            var query = world.Query(matcher);
            var reactiveQuery = new ReactiveQuery(query, dispatcher, trigger, filter);

            selfDisposable = reactiveQuery;
            selfAction = context => {
                if (!reactiveQuery.TryBeginExecution()) {
                    return;
                }
                try {
                    system.Execute(context, reactiveQuery);
                }
                finally {
                    reactiveQuery.EndExecution();
                }
            };
        }

        if (children != null) {
            SystemStage childrenStage;
            try {
                childrenStage = children.CreateStage(world);
            }
            catch (Exception creationError) {
                var result = Outcome<Exception>.Failure(creationError);
                if (selfDisposable != null) {
                    result = result.Attempt(selfDisposable, static (in resource) => resource.Dispose());
                }
                childrenStage = result.ThrowFailure<SystemStage>();
            }
            var executeSystem = selfAction;

            disposable = selfDisposable != null
                ? new CompositeDisposable(selfDisposable, childrenStage)
                : childrenStage;

            return context => {
                executeSystem(context);
                childrenStage.Execute(context, applyCommands: false);
            };
        }
        else {
            disposable = selfDisposable;
            return selfAction;
        }
    }
}

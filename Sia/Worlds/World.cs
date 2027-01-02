using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

public sealed partial class World : IReactiveEntityQuery, IEventSender
{
    public event Action<World>? OnDisposed;

    public int Count { get; internal set; }
    private enum ClosePhase : byte { Open, Clearing, Notifying, Closed }
    private ClosePhase _closePhase;
    public bool IsDisposed => _closePhase != ClosePhase.Open;
    public bool IsDisposalComplete => _closePhase == ClosePhase.Closed && !HasUnfinishedDisposals;
    public int Version { get; private set; }

    public WorldDispatcher Dispatcher { get; }
    public IWorldCommandQueue Commands {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get {
            if (Volatile.Read(ref _commands) is { } commands) return commands;
            var created = new WorldCommandQueue(this);
            return Interlocked.CompareExchange(ref _commands, created, null) ?? created;
        }
    }

    private WorldCommandQueue? _commands;
    private int _tickThread;
    private bool _tickCommitted;
    private long _tickGeneration;
    private int _lifecycleDepth;

    internal readonly ref struct LifecycleScope
    {
        private readonly World _world;

        public LifecycleScope(World world)
        {
            _world = world;
            world._lifecycleDepth++;
        }

        public void Dispose() => _world._lifecycleDepth--;
    }

    internal bool CanSkipTick {
        get {
            var thread = Volatile.Read(ref _tickThread);
            if (thread != 0) return thread == Environment.CurrentManagedThreadId;
            // A different thread could have drained the queue while entering its tick.
            return Volatile.Read(ref _commands) is not { IsEmpty: false } && Volatile.Read(ref _tickThread) == 0;
        }
    }

    internal readonly ref struct Tick
    {
        public World? Owner { get; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Tick(World world)
        {
            var thread = Environment.CurrentManagedThreadId;
            if (Volatile.Read(ref world._tickThread) == thread) {
                if (!world.IsOwnerThread) World.ThrowNotOwner();
                return;
            }
            if (Interlocked.CompareExchange(ref world._tickThread, thread, 0) != 0) {
                throw new InvalidOperationException("The world is ticking on another thread.");
            }
            var disposed = world.IsDisposed;
            if (disposed || world.Actor is { IsOwnerThread: false }) {
                Volatile.Write(ref world._tickThread, 0);
                ObjectDisposedException.ThrowIf(disposed, world);
                ThrowNotOwner();
            }
            Owner = world;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Commit()
        {
            if (Owner is { } world) Volatile.Read(ref world._commands)?.Drain(world);
        }

        public void Dispose()
        {
            if (Owner is { } world) Volatile.Write(ref world._tickThread, 0);
        }
    }

    public ref struct TickScope
    {
        private Tick _tick;
        private readonly long _generation;

        public readonly World? Owner
            => _tick.Owner is { } world && Volatile.Read(ref world._tickGeneration) == _generation
                ? world : null;

        public TickScope(World world)
        {
            if (!world.IsOwnerThread) World.ThrowNotOwner();
            ObjectDisposedException.ThrowIf(world.IsDisposed, world);
            _tick = new Tick(world);
            _generation = world._tickGeneration;
        }

        public readonly void Commit()
        {
            if (Owner is not { } world || world._tickCommitted) return;
            world._tickCommitted = true;
            _tick.Commit();
        }

        public void Dispose()
        {
            if (Owner is not { } world) return;
            world._tickCommitted = false;
            Volatile.Write(ref world._tickGeneration, unchecked(_generation + 1));
            _tick.Dispose();
            _tick = default;
        }
    }

    internal EntityStatePool EntityStates { get; } = new();

    private readonly object _actorLifecycleLock = new();
    private WorldActor? _actor;

    public World()
    {
        Dispatcher = new WorldDispatcher(this);
    }

    ~World()
    {
        Dispose(false);
    }

    private void Dispose(bool disposing)
    {
        var started = false;
        WorldActor.CleanupScope cleanup = default;
        var result = Outcome<Exception>.Success;
        try {
            Tick tick;
            lock (_actorLifecycleLock) {
                if (IsDisposed) return;
                if (_actor is { IsCompleted: false }) {
                    if (!disposing) return;
                    throw new InvalidOperationException(
                        "The world is bound to a WorldActor that has not completed. " +
                        "Call WorldActor.CompleteAndDispose(...) instead of World.Dispose() directly.");
                }
                cleanup = new(_actor);
                tick = disposing ? new Tick(this) : default;
            }

            using (tick) {
                if (disposing) EnsureLifecycleIdle(disposing: true);
                _closePhase = ClosePhase.Clearing;
                started = true;
            }

            result = result.Attempt(this, static (in world) => world.ClearHosts())
                .Attempt(EntityStates, static (in states) => states.Retire())
                .Attempt(this, static (in world) => world.ClearAddons());
            if (_pendingIndexes is not null) {
                foreach (var changes in _pendingIndexes.Values) changes.Dispose();
                _pendingIndexes = null;
            }
            _closePhase = ClosePhase.Notifying;
            result = NotifyObservers(OnDisposed, this, result)
                .Attempt(Dispatcher, static (in dispatcher) => dispatcher.Clear());
            OnDisposed = null;
            OnAddonCreated = null;
            OnAddonRemoved = null;
            OnEntityHostAdded = null;
            OnEntityHostRemoved = null;
            OnClearingHosts = null;
        }
        catch (Exception error) {
            result = result.Combine(Outcome<Exception>.Failure(error));
        }
        finally {
            result = cleanup.Finish(result);
            if (started) _closePhase = ClosePhase.Closed;
        }
        if (disposing) result.ThrowIfFailed();
    }

    public void Dispose()
    {
        if (HasPendingDisposals) RetryDisposals();
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private static Outcome<Exception> NotifyObservers<T>(Action<T>? observers, T value, Outcome<Exception> result)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(observers)) {
            result = result.Attempt((observer, value), static (in call) => call.observer(call.value));
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Send<TEvent>(Entity target, in TEvent e)
        where TEvent : IEvent
        => Dispatcher.Send(target, e);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Execute<TCommand>(Entity target, in TCommand command)
        where TCommand : ICommand
        => Execute(target, command, owned: false);

    internal void Execute<TCommand>(Entity target, in TCommand command, bool owned)
        where TCommand : ICommand
    {
        using var operation = BeginCommand(target, owned);
        command.Execute(this, target);
        Dispatcher.Publish(target, command);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Execute<TComponent, TCommand>(
        Entity target, ref TComponent component, in TCommand command)
        where TCommand : ICommand<TComponent>
        => Execute(target, ref component, command, owned: false);

    internal void Execute<TComponent, TCommand>(
        Entity target, ref TComponent component, in TCommand command, bool owned)
        where TCommand : ICommand<TComponent>
    {
        using var operation = BeginCommand(target, owned);
        command.Execute(this, target, ref component);
        Dispatcher.Publish(target, command);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private LifecycleScope BeginCommand(Entity target, bool owned)
    {
        if (!IsOwnerThread) ThrowNotOwner();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if ((owned ? this : EntityWorldOwner.TryGet(target)) is { } owner) {
            if (owner != this) {
                throw new ArgumentException("The entity belongs to a different world.", nameof(target));
            }
            if (target.GetStateUnchecked().IsUnpublished) {
                EntityState.ThrowUnpublished();
            }
        }
        return new LifecycleScope(this);
    }

    internal void EnsureCanDisposeChild(bool prepare)
    {
        if (_closePhase == ClosePhase.Clearing) {
            throw new InvalidOperationException("The child world is clearing its resources.");
        }
        if (IsDisposed) return;
        if (!prepare && Actor is { IsCompleted: false } actor) {
            actor.EnsureCanDrain();
        }
        else {
            if (Actor?.TryRunCleanup((World: this, prepare),
                static (in item) => item.World.EnsureCanDisposeChild(item.prepare)) == true) return;
            using var tick = new Tick(this);
            EnsureLifecycleIdle(disposing: prepare);
            if (prepare) return;
        }
        foreach (var child in _subWorlds) child.World.EnsureCanDisposeChild(prepare: false);
    }

    private void EnsureLifecycleIdle(bool disposing = false)
    {
        if (!CanReleaseHosts || _hostOperationDepth != 0 || _lifecycleDepth != 0
            || _clearingAddons || _activeAddon >= 0 || _initializingQueries.Count != 0) {
            throw new InvalidOperationException("Cannot change world ownership during lifecycle operations.");
        }
        EnsureAddonsIdle(disposing);
    }

    internal void BindActor(WorldActor actor)
    {
        lock (_actorLifecycleLock) {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_actor is not null) throw new InvalidOperationException("The world is already bound to an actor.");
            if (EntityStates.ExternalClaims != 0 || ExternalHostLinks != 0) {
                throw new InvalidOperationException("Cannot bind an actor while entity ownership spans multiple worlds.");
            }
            using var tick = new Tick(this);
            if (tick.Owner == null) throw new InvalidOperationException("The world is ticking.");
            EnsureLifecycleIdle();
            Volatile.Write(ref _actor, actor);
        }
    }

    public WorldActor? Actor => Volatile.Read(ref _actor);

    internal int ExternalHostLinks { get; set; }

    internal void ClaimExternally(EntityState state, World destination)
    {
        lock (_actorLifecycleLock) {
            if (_actor != null || destination.Actor != null) {
                throw new InvalidOperationException("An actor-bound world cannot share entity ownership with another world.");
            }
            EntityStates.ClaimExternally(state);
        }
    }

    private WorldActor BoundActor => Actor ?? throw new InvalidOperationException("The world is not bound to an actor.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Post(IWorldMessage message) => BoundActor.Post(message);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Post(in CommandRequest request) => BoundActor.Post(request);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Post<TEvent>(Entity target, in TEvent e)
        where TEvent : IEvent
        => BoundActor.Post(target, e);

    public bool IsOwnerThread => Actor is not { IsOwnerThread: false };

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    internal static void ThrowNotOwner()
        => throw new InvalidOperationException(
            "World operations must run on the actor owner thread. Post a message to the WorldActor instead.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public WorldEntity Spawn()
        => new(this, this.Create());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public WorldEntity Spawn<TEntity>(in TEntity initial)
        where TEntity : struct, IHList
        => new(this, this.Create(initial));
}

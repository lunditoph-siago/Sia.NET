using System.Runtime.CompilerServices;
using Sia.Reactors;

namespace Sia.Reactive;

public delegate void ReactiveQueryAction<TCapture>(
    Entity entity,
    scoped in TCapture capture)
    where TCapture : struct;

public delegate void ReactiveGlobalEventAction<TEvent, TCapture>(
    Entity target,
    scoped in TEvent @event,
    scoped in TCapture capture)
    where TEvent : IEvent
    where TCapture : struct;

public static class HooksExtensions
{
    private sealed class QueryHook<TTypeUnion, TCapture>(Reconciler owner)
        : DeferredEffect<(TCapture Capture, ReactiveQueryAction<TCapture> Added, ReactiveQueryAction<TCapture> Removed)>(owner)
        where TTypeUnion : ITypeUnion, new()
        where TCapture : struct
    {
        private QuerySubscription _subscription = null!;

        public override void Setup()
            => _subscription = new(Owner.World.Query<TTypeUnion>(),
                entity => {
                    if (Owner.IsRetired) return;
                    var binding = Current;
                    binding.Added?.Invoke(entity, binding.Capture);
                },
                entity => {
                    if (Owner.IsRetired) return;
                    var binding = Current;
                    binding.Removed?.Invoke(entity, binding.Capture);
                });

        public override Action Detach() => _subscription.Dispose;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UseQuery<TTypeUnion, TCapture>(
        this ref Hooks hooks,
        scoped in TCapture capture,
        [NestedCallback] ReactiveQueryAction<TCapture> onAdded,
        [NestedCallback] ReactiveQueryAction<TCapture> onRemoved)
        where TTypeUnion : ITypeUnion, new()
        where TCapture : struct
    {
        ArgumentNullException.ThrowIfNull(onAdded);
        ArgumentNullException.ThrowIfNull(onRemoved);
        var query = hooks.NextEffect(static owner => new QueryHook<TTypeUnion, TCapture>(owner));
        query.Update((capture, onAdded, onRemoved));
    }

    private sealed class EventHook<TEvent, TCapture>(Reconciler owner)
        : DeferredEffect<(TCapture Capture, ReactiveGlobalEventAction<TEvent, TCapture> Action)>(owner)
        where TEvent : IEvent
        where TCapture : struct
    {
        private WorldDispatcher _dispatcher = null!;
        private WorldDispatcher.Listener<TEvent> _listener = null!;

        public override void Setup()
        {
            _dispatcher = Owner.World.Dispatcher;
            _listener = (Entity target, in TEvent e) => {
                if (Owner.IsRetired) return false;
                var binding = Current;
                binding.Action?.Invoke(target, e, binding.Capture);
                return false;
            };
            _dispatcher.Listen(_listener);
        }

        public override Action Detach() => () => _dispatcher.RetireListener(_listener);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UseEvent<TEvent, TCapture>(
        this ref Hooks hooks,
        scoped in TCapture capture,
        [NestedCallback] ReactiveGlobalEventAction<TEvent, TCapture> action)
        where TEvent : IEvent
        where TCapture : struct
    {
        ArgumentNullException.ThrowIfNull(action);
        var listener = hooks.NextEffect(static owner => new EventHook<TEvent, TCapture>(owner));
        listener.Update((capture, action));
    }

    private readonly unsafe struct EventCall<TEvent, TCapture>(
        in TCapture capture, delegate* managed<Entity, in TEvent, in TCapture, void> action)
        where TEvent : IEvent
        where TCapture : struct
    {
        private readonly TCapture _capture = capture;
        private readonly delegate* managed<Entity, in TEvent, in TCapture, void> _action = action;

        public static void Invoke(Entity target, scoped in TEvent e, scoped in EventCall<TEvent, TCapture> call)
            => call._action(target, in e, in call._capture);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UseEvent<TEvent, TCapture>(
        this ref Hooks hooks,
        scoped in TCapture capture,
        delegate* managed<Entity, in TEvent, in TCapture, void> action)
        where TEvent : IEvent
        where TCapture : struct
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        var call = new EventCall<TEvent, TCapture>(capture, action);
        hooks.UseEvent<TEvent, EventCall<TEvent, TCapture>>(call, EventCall<TEvent, TCapture>.Invoke);
    }
}

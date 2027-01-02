using System.Runtime.CompilerServices;

namespace Sia.Reactive;

public delegate void ReactiveEventAction<TEvent, TCapture>(
    scoped in TEvent @event,
    scoped in TCapture capture)
    where TEvent : IEvent
    where TCapture : struct;

public readonly record struct EventActionTerm<TEvent, TCapture>(
    TCapture Capture,
    ReactiveEventAction<TEvent, TCapture> Action)
    : ITerm<EventActionTerm<TEvent, TCapture>>
    where TEvent : IEvent
    where TCapture : struct
{
    public static int SlotCount => 1;

    public static void Mount(
        in EventActionTerm<TEvent, TCapture> self,
        ref GraphContext context)
        => Bind(default, self, ref context);

    public static void Reconcile(
        in EventActionTerm<TEvent, TCapture> previous,
        in EventActionTerm<TEvent, TCapture> next,
        ref GraphContext context)
        => Bind(context.PeekSlot(), next, ref context);

    private static void Bind(Entity node, in EventActionTerm<TEvent, TCapture> term, ref GraphContext context)
    {
        var target = context.Output;
        if (!target.IsValid) {
            throw new InvalidOperationException(
                "Reactive.On action must be declared inside Reactive.Entity children.");
        }
        if (!node.IsValid) {
            context.MountEffect(new Listener(context.Reconciler), (target, term));
            return;
        }
        var listener = (Listener)node.GetUnchecked<EffectNode>().Cleanup;
        listener.Reconcile(target, term);
        context.Advance();
    }

    private sealed class Listener(Reconciler owner)
        : DeferredEffect<(Entity Target, EventActionTerm<TEvent, TCapture> Term)>(owner), IEventListener<Entity>
    {
        public void Reconcile(Entity target, in EventActionTerm<TEvent, TCapture> next)
        {
            if (Disposed) throw new InvalidOperationException("Cannot reconcile an unmounted reactive event action.");
            Update((target, next), Current.Target == target ? Change.Bind : Change.Replace);
        }

        public override void Setup() => Owner.World.Dispatcher.Listen(Current.Target, this);

        public override Action Detach()
        {
            var target = Current.Target;
            return () => Owner.World.Dispatcher.RetireListener(target, this);
        }

        public bool OnEvent<TActual>(Entity target, in TActual @event)
            where TActual : IEvent
        {
            if (!Mounted || target != Current.Target || typeof(TActual) != typeof(TEvent) || Owner.IsRetired) return false;
            ref var actual = ref Unsafe.AsRef(in @event);
            var term = Current.Term;
            term.Action(Unsafe.As<TActual, TEvent>(ref actual), term.Capture);
            return false;
        }
    }
}

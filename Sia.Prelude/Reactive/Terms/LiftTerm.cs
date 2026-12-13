namespace Sia.Reactive;

public readonly record struct LiftTerm<TSpec>(TSpec Props) : ITerm<LiftTerm<TSpec>>
    where TSpec : struct, ISpec, IEquatable<TSpec>
{
    public static int SlotCount => 1;

    public static void Mount(in LiftTerm<TSpec> self, ref GraphContext ctx)
        => ctx.SetSlot(ctx.Reconciler.MountSub(
            self.Props,
            ctx.Cell,
            ctx.Depth + 1,
            ctx.NextSlotIndex,
            ctx.Schedule,
            ctx.Scope,
            ctx.Output));

    public static void Reconcile(
        in LiftTerm<TSpec> prev, in LiftTerm<TSpec> next, ref GraphContext ctx)
    {
        var sub = ctx.PeekSlot();
        if (sub is not { IsValid: true } cell) {
            Mount(next, ref ctx);
            return;
        }
        if (!cell.GetUnchecked<Cell>().Expanded) {
            ctx.RemountRange(1);
            Mount(next, ref ctx);
            return;
        }
        if (!prev.Props.Equals(next.Props)) {
            ctx.Reconciler.UpdateMount(cell, next.Props);
        }
        ctx.Advance();
    }
}

namespace Sia.Reactive;

public readonly record struct LiftTerm<TSpec>(TSpec Props) : ITerm<LiftTerm<TSpec>>
    where TSpec : struct, ISpec, IEquatable<TSpec>
{
    public static int SlotCount => 1;

    public static void Mount(in LiftTerm<TSpec> self, ref GraphContext ctx)
        => ctx.MountChild(self.Props);

    public static void Reconcile(
        in LiftTerm<TSpec> prev, in LiftTerm<TSpec> next, ref GraphContext ctx)
    {
        var sub = ctx.PeekSlot();
        if (sub is not { IsValid: true } cell) {
            Mount(next, ref ctx);
            return;
        }
        if (!ctx.TryReuseCell(cell)) {
            ctx.RemountRange(1);
            Mount(next, ref ctx);
            return;
        }
        var equal = prev.Props.Equals(next.Props);
        ObjectDisposedException.ThrowIf(ctx.Reconciler.IsRetired, ctx.Reconciler);
        if (!equal) {
            ctx.UpdateChild(cell, next.Props);
        }
        ctx.Advance();
    }
}

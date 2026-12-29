using Sia.Reactive;

using BranchList = Sia.HList<Sia.Tests.Reactive.BranchValue, Sia.EmptyHList>;

namespace Sia.Tests.Reactive;

public class ReactiveTermTests
{
    [Fact]
    public void Cond_SwitchesOwnershipWithoutLeakingTheInactiveBranch()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var probe = new BranchProbe();
        var mount = reconciler.Mount(new BranchSpec(probe));

        Assert.Single(world.FindAll<BranchValue>());
        probe.Visible.Set(false);
        reconciler.Flush();

        Assert.Empty(world.FindAll<BranchValue>());

        probe.Visible.Set(true);
        reconciler.Flush();
        Assert.Single(world.FindAll<BranchValue>());

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void Either_CoalescesChangesAndUnmountsTheOutgoingBranchInReverseOrder()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var calls = new List<string>();
        var probe = new BranchProbe();
        var mount = reconciler.Mount(new EitherSpec(calls, probe));

        Assert.Equal(["mount first.1", "mount first.2"], calls);
        calls.Clear();

        probe.Visible.Set(false);
        reconciler.Flush();

        Assert.Equal(["unmount first.2", "unmount first.1", "mount second"], calls);
        calls.Clear();

        probe.Visible.Set(true);
        reconciler.Flush();

        Assert.Equal(["unmount second", "mount first.1", "mount first.2"], calls);
        calls.Clear();

        foreach (var value in new[] { false, true, false, true, false }) {
            probe.Visible.Set(value);
        }
        reconciler.Flush();

        Assert.Equal(["unmount first.2", "unmount first.1", "mount second"], calls);

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void Effect_FollowsMountReconcileAndUnmount()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var calls = new List<string>();
        var mount = reconciler.Mount(new EffectSpec(calls, "1"));

        mount.Update(new EffectSpec(calls, "2"));
        reconciler.Flush();
        mount.Unmount();

        Assert.Equal(["mount 1", "reconcile 1 -> 2", "unmount 2"], calls);
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void FailedEffectMountStillAttemptsItsInverse()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var calls = new List<string>();

        var error = Assert.Throws<InvalidOperationException>(
            () => reconciler.Mount(new FailingMountEffectSpec(calls)));

        Assert.Equal("effect mount failed", error.Message);
        Assert.Equal(["mount", "unmount"], calls);
    }

    [Fact]
    public void Cond_CleansUpSiblingsBeforeReportingAnUnmountFailure()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var calls = new List<string>();
        var probe = new BranchProbe();
        var mount = reconciler.Mount(new FailingTeardownSpec(calls, probe));

        Assert.Equal(["mount ok", "mount failing"], calls);
        calls.Clear();

        probe.Visible.Set(false);
        var error = Assert.Throws<InvalidOperationException>(reconciler.Flush);
        Assert.Equal("teardown failed", error.Message);

        Assert.Equal(["unmount failing", "unmount ok"], calls);

        mount.Unmount();
    }
}

public readonly record struct BranchValue(int Value);

public sealed class BranchProbe
{
    public StateRef<bool> Visible;
}

public readonly record struct BranchSpec(BranchProbe Probe)
    : ISpec<BranchSpec, bool, CondTerm<EntityTerm<BranchList, UnitTerm>>>
{
    public static bool InitialState(in BranchSpec props) => true;

    public static CondTerm<EntityTerm<BranchList, UnitTerm>> Expand(
        in BranchSpec props,
        in bool state,
        in ExpandContext context)
    {
        props.Probe.Visible = context.UseState<bool>();
        return Term.Cond(state, Term.Entity(HList.From(new BranchValue(1))));
    }
}

public readonly record struct EitherSpec(List<string> Calls, BranchProbe Probe)
    : ISpec<EitherSpec, bool,
        EitherTerm<Group<EffectTerm<RecordingEffect>, EffectTerm<RecordingEffect>>, EffectTerm<RecordingEffect>>>
{
    public static bool InitialState(in EitherSpec props) => true;

    public static EitherTerm<Group<EffectTerm<RecordingEffect>, EffectTerm<RecordingEffect>>, EffectTerm<RecordingEffect>>
        Expand(in EitherSpec props, in bool state, in ExpandContext context)
    {
        props.Probe.Visible = context.UseState<bool>();
        return Term.Either(
            state,
            Term.Group(
                Term.Effect(new RecordingEffect(props.Calls, "first.1")),
                Term.Effect(new RecordingEffect(props.Calls, "first.2"))),
            Term.Effect(new RecordingEffect(props.Calls, "second")));
    }
}

public readonly record struct EffectSpec(List<string> Calls, string Value)
    : ISpec<EffectSpec, Unit, EffectTerm<RecordingEffect>>
{
    public static EffectTerm<RecordingEffect> Expand(
        in EffectSpec props,
        in Unit state,
        in ExpandContext context)
        => Term.Effect(new RecordingEffect(props.Calls, props.Value));
}

public readonly record struct RecordingEffect(List<string> Calls, string Value)
    : IEffect<RecordingEffect>
{
    public static void Mount(in RecordingEffect self)
        => self.Calls.Add($"mount {self.Value}");

    public static void Reconcile(in RecordingEffect previous, in RecordingEffect next)
        => next.Calls.Add($"reconcile {previous.Value} -> {next.Value}");

    public static void Unmount(in RecordingEffect self)
        => self.Calls.Add($"unmount {self.Value}");
}

public readonly record struct FailingTeardownEffect(List<string> Calls) : IEffect<FailingTeardownEffect>
{
    public static void Mount(in FailingTeardownEffect self) => self.Calls.Add("mount failing");
    public static void Reconcile(in FailingTeardownEffect previous, in FailingTeardownEffect next) {}

    public static void Unmount(in FailingTeardownEffect self)
    {
        self.Calls.Add("unmount failing");
        throw new InvalidOperationException("teardown failed");
    }
}

public readonly record struct FailingMountEffect(List<string> Calls)
    : IEffect<FailingMountEffect>
{
    public static void Mount(in FailingMountEffect self)
    {
        self.Calls.Add("mount");
        throw new InvalidOperationException("effect mount failed");
    }

    public static void Reconcile(
        in FailingMountEffect previous,
        in FailingMountEffect next) {}

    public static void Unmount(in FailingMountEffect self)
        => self.Calls.Add("unmount");
}

public readonly record struct FailingMountEffectSpec(List<string> Calls)
    : ISpec<FailingMountEffectSpec, Unit, EffectTerm<FailingMountEffect>>
{
    public static EffectTerm<FailingMountEffect> Expand(
        in FailingMountEffectSpec props,
        in Unit state,
        in ExpandContext context)
        => Term.Effect(new FailingMountEffect(props.Calls));
}

public readonly record struct FailingTeardownSpec(List<string> Calls, BranchProbe Probe)
    : ISpec<FailingTeardownSpec, bool,
        CondTerm<Group<EffectTerm<RecordingEffect>, EffectTerm<FailingTeardownEffect>>>>
{
    public static bool InitialState(in FailingTeardownSpec props) => true;

    public static CondTerm<Group<EffectTerm<RecordingEffect>, EffectTerm<FailingTeardownEffect>>> Expand(
        in FailingTeardownSpec props,
        in bool state,
        in ExpandContext context)
    {
        props.Probe.Visible = context.UseState<bool>();
        return Term.Cond(
            state,
            Term.Group(
                Term.Effect(new RecordingEffect(props.Calls, "ok")),
                Term.Effect(new FailingTeardownEffect(props.Calls))));
    }
}

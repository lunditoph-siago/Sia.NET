using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class ReactiveSubscriptionTests
{
    [Fact]
    public void UseEvent_RetiresOnlyTheUnmountedListenerDuringNestedDispatch()
    {
        using var world = new World();
        var target = world.Create(HList.From(1));
        var calls = new List<(int Capture, int Message)>();

        ReactiveMount<int> first = default;
        first = world.Mount(
            (in int value, ref Hooks hooks) => {
                hooks.UseEvent<SetMultiplier, int>(value,
                    (Entity entity, in SetMultiplier message, in int capture) => {
                        calls.Add((capture, message.Value));
                        if (message.Value == 1) {
                            first.Unmount();
                            world.Send(entity, new SetMultiplier(2));
                        }
                    });
                return None;
            },
            0);
        var second = world.Mount(
            (in int value, ref Hooks hooks) => {
                hooks.UseEvent<SetMultiplier, int>(value,
                    (Entity _, in SetMultiplier message, in int capture) => calls.Add((capture, message.Value)));
                return None;
            },
            20);

        first.Update(10);
        world.FlushReactive();

        world.Send(target, new SetMultiplier(1));
        Assert.False(first.IsMounted);
        Assert.True(second.IsMounted);
        world.Send(target, new SetMultiplier(3));
        Assert.Equal([(10, 1), (20, 2), (20, 1), (20, 3)], calls);

        second.Unmount();
        world.Send(target, new SetMultiplier(4));
        Assert.Equal(4, calls.Count);
    }
}

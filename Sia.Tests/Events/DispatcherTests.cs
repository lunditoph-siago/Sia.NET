namespace Sia.Tests.Events;

public class DispatcherTests
{
    private sealed class CountingListener<TTarget> : IEventListener<TTarget>
    {
        public int Count { get; private set; }

        public bool OnEvent<TEvent>(TTarget target, in TEvent e)
            where TEvent : IEvent
        {
            Count++;
            return false;
        }
    }

    public readonly record struct AssertCommand(int Expected) : ICommand
    {
        public void Execute(World world, Entity target) {}
    }

    [Fact]
    public void Send_RoutesByTypeAndTargetAfterAnUnobservedEvent()
    {
        var dispatcher = new Dispatcher<int, IEvent>();
        dispatcher.Send(1, new AssertCommand(1));

        var typedCount = 0;
        var targetListener = new CountingListener<int>();
        dispatcher.Listen((int target, in AssertCommand e) => {
            typedCount++;
            Assert.Equal(e.Expected, target);
            Assert.Throws<InvalidOperationException>(
                () => dispatcher.Unlisten(1, targetListener));
            return false;
        });
        dispatcher.Listen(1, targetListener);
        Assert.False(dispatcher.Unlisten(1, new CountingListener<int>()));

        dispatcher.Send(1, new AssertCommand(1));
        Assert.Equal(1, targetListener.Count);
        dispatcher.Send(2, new AssertCommand(2));

        Assert.Equal(2, typedCount);
        Assert.Equal(1, targetListener.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unlisten_RecyclesTheListenerListWithoutLeakingAcrossTargets(bool removeAll)
    {
        var dispatcher = new Dispatcher<int, IEvent>();
        var first = new CountingListener<int>();
        var second = new CountingListener<int>();
        dispatcher.Listen(1, first);

        if (removeAll) dispatcher.UnlistenAll(1);
        else Assert.True(dispatcher.Unlisten(1, first));
        dispatcher.Listen(2, second);

        dispatcher.Send(1, new AssertCommand(1));
        dispatcher.Send(2, new AssertCommand(2));
        Assert.Equal(0, first.Count);
        Assert.Equal(1, second.Count);
    }

    [Fact]
    public void TargetListener_SurvivesEntitySlotCompaction()
    {
        using var world = new World();
        var first = world.Create();
        var target = world.Create();
        var listener = new CountingListener<Entity>();
        world.Dispatcher.Listen(target, listener);

        first.Destroy();
        world.Send(target, new AssertCommand(0));

        Assert.Equal(1, listener.Count);
    }
}

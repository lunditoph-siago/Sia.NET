namespace Sia.Tests.Events;

public class EventChannelTests
{
    private record Message(int Id, int Priority) : ISortableEvent;

    private sealed record DeferredMessage(int Id) : Message(Id, 0), IDeferrableEvent<int>
    {
        public bool Pending { get; set; } = true;
        public bool ShouldDefer(in int target) => Pending;
    }

    private sealed class Receiver(EventChannel<int, Message> channel) : IEventSender<int, Message>
    {
        public List<int> Received { get; } = [];

        public void Send<TEvent>(int target, in TEvent e)
            where TEvent : Message
        {
            Received.Add(e.Id);
            if (e.Id == 2) channel.Send(target, new Message(5, 5));
        }
    }

    [Fact]
    public void Relay_OrdersTiesAndDefersReentrantEvents()
    {
        var channel = new EventChannel<int, Message>();
        var receiver = new Receiver(channel);
        var deferred = new DeferredMessage(4);
        channel.Send(1, new Message(1, 5));
        channel.Send(1, new Message(2, -1));
        channel.Send(1, new Message(3, 5));
        channel.Send(1, deferred);

        channel.Relay(receiver);
        Assert.Equal([2, 1, 3], receiver.Received);

        receiver.Received.Clear();
        deferred.Pending = false;
        channel.Relay(receiver);
        Assert.Equal([4, 5], receiver.Received);

        receiver.Received.Clear();
        channel.Relay(receiver);
        Assert.Empty(receiver.Received);
    }
}

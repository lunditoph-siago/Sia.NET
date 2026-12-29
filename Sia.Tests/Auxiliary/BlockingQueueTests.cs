namespace Sia.Tests.Auxiliary;

public class BlockingQueueTests
{
    [Fact]
    public void Complete_RejectsNewItemsButDrainsPendingItemsInOrder()
    {
        var queue = new BlockingQueue<int>();
        queue.Enqueue(1);
        queue.Enqueue(2);
        Assert.True(queue.TryPeek(out var head));
        Assert.Equal(1, head);

        queue.Complete();
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(3));
        Assert.True(queue.Dequeue(out var first));
        Assert.Equal(1, first);
        Assert.True(queue.TryDequeue(out var second));
        Assert.Equal(2, second);
        Assert.False(queue.Dequeue(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dequeue_WaitsForAnItemOrCompletion(bool enqueue)
    {
        var queue = new BlockingQueue<int>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = BlockingTask.Run(() => {
            started.SetResult();
            var success = queue.Dequeue(out var item);
            return (success, item);
        });

        try {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(worker.IsCompleted);
            if (enqueue) queue.Enqueue(2);
            else queue.Complete();

            var result = await worker.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(enqueue, result.success);
            Assert.Equal(enqueue ? 2 : 0, result.item);
        }
        finally {
            queue.Complete();
        }
    }
}

using System.Diagnostics;

namespace Sia.Tests.Systems;

public partial record struct FrameCounter([Sia] int Value);

public class ExtractFrameTests
{
    private readonly record struct FrameSnapshot(int EntityId, int FrameValue);

    private sealed class FrameSnapshotSystem : SnapshotExtractSystem<FrameSnapshot>
    {
        protected override IEntityMatcher ExtractMatcher => Matchers.Of<FrameCounter>();
        public FrameSnapshot[] Rendered { get; private set; } = [];

        protected override FrameSnapshot Extract(Entity entity)
            => new(entity.Id.Value, entity.Get<FrameCounter>().Value);

        protected override void Render(ReadOnlySpan<FrameSnapshot> data) => Rendered = data.ToArray();
    }

    [Fact]
    public void Tick_PublishesEveryExtractedFrameToTheRenderThread()
    {
        using var world = new World();
        const int entityCount = 100;
        const int frameCount = 30;
        for (var i = 0; i < entityCount; i++) {
            world.Create(HList.From(new FrameCounter(0)));
        }

        var system = new FrameSnapshotSystem();
        using var stage = SystemChain.Empty.Add(() => system).CreateStage(world);
        var expectedFrame = 0;
        using var renderThread = new RenderThreadHarness("SnapshotRenderThread", () => {
            stage.Tick();
            Assert.Equal(entityCount, system.Rendered.Length);
            Assert.All(system.Rendered, snapshot => Assert.Equal(expectedFrame, snapshot.FrameValue));
            expectedFrame++;
        });

        var stopwatch = Stopwatch.StartNew();
        for (var frame = 0; frame < frameCount; frame++) {
            system.RunExtract();
            renderThread.RunFrame();
            world.ForSlice((ref FrameCounter counter) => counter.Value = frame + 1);
        }

        stopwatch.Stop();
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Stress test took {stopwatch.Elapsed.TotalSeconds:F1}s, expected < 10s.");
    }

    [Fact]
    public void Drain_PreservesPendingDataAfterChannelCompletion()
    {
        using var channel = new ExtractChannel<int>(capacity: 3);
        Assert.True(channel.TryWrite(1));
        Assert.True(channel.TryWrite(2));
        Assert.True(channel.TryWrite(3));
        Assert.False(channel.TryWrite(4));

        var received = new List<int>();
        Assert.Equal(3, channel.Drain(received.Add));
        Assert.Equal([1, 2, 3], received);
        Assert.False(channel.TryRead(out _));

        Assert.True(channel.TryWrite(4));
        channel.Dispose();
        Assert.False(channel.TryWrite(5));
        Assert.Equal(1, channel.Drain(received.Add));
        Assert.Equal([1, 2, 3, 4], received);
        Assert.True(channel.Reader.Completion.IsCompleted);
    }

    [Fact]
    public void Drain_DeliversEachBatchInWriteOrderOnTheRenderThread()
    {
        using var channel = new ExtractChannel<int>(capacity: 256);

        const int frameCount = 50;

        var received = new List<int>();
        using var renderThread = new RenderThreadHarness("ChannelRenderThread", () => {
            Assert.Equal(3, channel.Drain(received.Add));
        });

        for (var frame = 0; frame < frameCount; frame++) {
            Assert.True(channel.TryWrite(frame * 3));
            Assert.True(channel.TryWrite(frame * 3 + 1));
            Assert.True(channel.TryWrite(frame * 3 + 2));
            renderThread.RunFrame();
        }

        Assert.Equal(Enumerable.Range(0, frameCount * 3), received);
    }

    [Fact]
    public void Tick_DeliversTheSameFrameToSnapshotAndChannel()
    {
        using var world = new World();
        var entity = world.Create(HList.From(new FrameCounter(0)));
        var snapshot = new FrameSnapshotSystem();
        using var stage = SystemChain.Empty.Add(() => snapshot).CreateStage(world);
        using var channel = new ExtractChannel<int>(capacity: 1);

        using var renderThread = new RenderThreadHarness("CombinedRenderThread", () => {
            stage.Tick();
            var value = Assert.Single(snapshot.Rendered).FrameValue;
            var messages = new List<int>();
            Assert.Equal(1, channel.Drain(messages.Add));
            Assert.Equal(value, Assert.Single(messages));
        });

        for (var frame = 0; frame < 20; frame++) {
            snapshot.RunExtract();
            Assert.True(channel.TryWrite(frame));
            renderThread.RunFrame();
            entity.Get<FrameCounter>().Value = frame + 1;
        }
    }

    private sealed class RenderThreadHarness : IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        private readonly AutoResetEvent _frameRequested = new(false);
        private readonly AutoResetEvent _frameCompleted = new(false);
        private readonly Action _renderFrame;
        private readonly Thread _thread;

        private Exception? _failure;
        private int _stopRequested;
        private int _disposed;

        public RenderThreadHarness(string threadName, Action renderFrame)
        {
            _renderFrame = renderFrame;
            _thread = new Thread(Run) {
                Name = threadName,
                IsBackground = true
            };
            _thread.Start();
        }

        public void RunFrame()
        {
            if (Volatile.Read(ref _disposed) != 0) {
                throw new ObjectDisposedException(nameof(RenderThreadHarness));
            }

            ThrowIfFailed();
            _frameRequested.Set();

            if (!_frameCompleted.WaitOne(Timeout)) {
                Volatile.Write(ref _stopRequested, 1);
                _frameRequested.Set();
                throw new TimeoutException("Render thread did not complete the frame in time.");
            }

            ThrowIfFailed();
        }

        private void Run()
        {
            while (true) {
                _frameRequested.WaitOne();

                if (Volatile.Read(ref _stopRequested) != 0) {
                    return;
                }

                try {
                    _renderFrame();
                }
                catch (Exception exception) {
                    Volatile.Write(ref _failure, exception);
                }
                finally {
                    _frameCompleted.Set();
                }

                if (Volatile.Read(ref _failure) is not null) {
                    return;
                }
            }
        }

        private void ThrowIfFailed()
        {
            if (Volatile.Read(ref _failure) is { } failure) {
                throw new InvalidOperationException("Render thread failed.", failure);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) {
                return;
            }

            Volatile.Write(ref _stopRequested, 1);
            _frameRequested.Set();

            if (!_thread.Join(Timeout)) {
                return;
            }

            _frameRequested.Dispose();
            _frameCompleted.Dispose();
        }
    }
}

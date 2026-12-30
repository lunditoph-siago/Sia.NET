namespace Sia.Tests.Auxiliary;

public class ContextTests
{
    [Fact]
    public void With_RestoresNestedValuesEvenWhenTheActionFails()
    {
        var previous = Context<string>.Current;
        Context<string>.With("outer", () => {
            Assert.Equal("outer", Context.Get<string>());
            Assert.Throws<InvalidOperationException>(() => Context<string>.With("inner", () => {
                Assert.Equal("inner", Context.Get<string>());
                throw new InvalidOperationException();
            }));
            Assert.Equal("outer", Context.Get<string>());
        });
        Assert.Same(previous, Context<string>.Current);
    }

    [Fact]
    public void WorkerContexts_RemainIsolatedAcrossJobs()
    {
        using var first = new ParallelRunner(1);
        using var second = new ParallelRunner(1);
        var setup = RunnerBarrier.Get();
        first.Run(() => Context<string>.Current = "first", setup);
        second.Run(() => Context<string>.Current = "second", setup);
        setup.WaitAndReturn();

        var read = RunnerBarrier.Get();
        string? firstValue = null, secondValue = null;
        first.Run(() => firstValue = Context.Get<string>(), read);
        second.Run(() => secondValue = Context.Get<string>(), read);
        read.WaitAndReturn();

        Assert.Equal("first", firstValue);
        Assert.Equal("second", secondValue);
    }
}

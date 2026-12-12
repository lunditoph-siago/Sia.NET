using System.Collections.Immutable;
using System.Numerics;

namespace Sia.Tests.Components;

public abstract record Test
{
    public Guid? Id { get; set; }
}

[SiaTemplate("TestObject")]
public record TestTemplate<T> : Test
{
    public T? Value { get; set; }

    [Sia(Item = "TestItem")]
    public ImmutableDictionary<Vector2, string> Test = ImmutableDictionary<Vector2, string>.Empty;

    [Sia(Item = "TestItem2")]
    public ImmutableArray<Vector2> Test2 = ImmutableArray<Vector2>.Empty;
}

public partial class TemplateTests
{
    [SiaTemplate("Frozen", Immutable = true)]
    public record FrozenTemplate(int Value);

    [SiaTemplate("Empty")]
    public record EmptyTemplate();

    [SiaTemplate("Silent")]
    public record SilentTemplate([property: Sia(NoCommands = true)] int Value);

    [SiaTemplate("Work")]
    public record WorkTemplate
    {
        public int Count { get; set; }

        [Sia(Item = "Task", GenerateSetCommand = false)]
        public ImmutableQueue<int> Pending { get; set; } = ImmutableQueue<int>.Empty;

        [Sia(Item = "Result", GenerateSetCommand = false)]
        public ImmutableStack<int> Done { get; set; } = ImmutableStack<int>.Empty;
    }

    private sealed class Commands : List<Type>, IGenericTypeHandler<ICommand>
    {
        public void Handle<T>() where T : ICommand => Add(typeof(T));
    }

    [Fact]
    public void TemplatesWithoutWritesHaveNoComponentCommands()
    {
        var commands = new Commands();
        Frozen.HandleCommandTypes(commands);
        Empty.HandleCommandTypes(commands);
        Silent.HandleCommandTypes(commands);
        Assert.Empty(commands);
    }

    [Fact]
    public void TemplateListsOnlyTheCommandsItsViewUses()
    {
        var commands = new Commands();
        Work.HandleCommandTypes(commands);
        Assert.Equal([typeof(Work.SetCount), typeof(Work.EnqueueTask), typeof(Work.PushResult)], commands);

        using var world = new World();
        var target = world.Create(HList.From(new Work(new WorkTemplate())));
        var view = new Work.View(target);
        view.Count = 1;
        view.EnqueueTask(value: 2);
        view.PushResult(value: 3);
        ref var work = ref target.Get<Work>();
        Assert.Equal(1, work.Count);
        Assert.Equal(2, work.Pending.Peek());
        Assert.Equal(3, work.Done.Peek());
    }

    [Fact]
    public void Template_Test()
    {
        const string value = "test";
        var obj = new TestObject<string>(new TestTemplate<string> { Value = value });

        Assert.Equal(value, obj.Value);
    }
}

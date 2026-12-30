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

public class TemplateTests
{
    [Fact]
    public void GeneratedView_EditsCollectionsAndResetsFromTheOriginalTemplate()
    {
        using var world = new World();
        var template = new TestTemplate<string> { Id = Guid.Empty, Value = "initial" };
        var component = new TestObject<string>(template);
        Assert.Equal("initial", component.Value);
        Assert.Equal(template.Id, component.Id);

        var entity = world.Create(HList.From(component));
        var view = new TestObject<string>.View(entity);
        view.Value = "changed";
        view.AddTestItem(Vector2.UnitX, "x");
        view.AddTestItem2(Vector2.UnitY);
        Assert.Equal("changed", view.Value);
        Assert.Equal("x", view.Test[Vector2.UnitX]);
        Assert.Equal(Vector2.UnitY, Assert.Single(view.Test2));

        world.Execute(entity, new TestObject<string>.Reset(template));
        Assert.Equal(component, view.GetRef());
    }
}

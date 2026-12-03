namespace Sia;

public interface IPureCommand<TComponent> : ICommand<TComponent>
{
    /// <summary>Applies the command directly to a component slot without requiring a World or an Entity.</summary>
    void Execute(ref TComponent component);
}

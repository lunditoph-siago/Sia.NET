using Sia.Examples.Notebook;
using Sia.Reactive;

namespace Sia.Examples;

public readonly record struct ExampleAppProps(
    NotebookLibrary Library,
    IRenderHost<ExampleItemView> Host,
    Action<State<ExampleAppState>> Bind);

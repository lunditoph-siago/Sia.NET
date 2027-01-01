using Sia.Reactive;

namespace Sia.Examples.Editor;

public readonly record struct EditorViewProps(
    IEditorView View,
    EditorState InitialState,
    Action<State<EditorState>, State<EditorViewport>> Bind);

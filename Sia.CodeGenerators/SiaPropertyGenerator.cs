using System.CodeDom.Compiler;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using static Sia.CodeGenerators.Common;

namespace Sia.CodeGenerators;

[Generator]
public sealed partial class SiaPropertyGenerator : IIncrementalGenerator
{
    public record PropertyInfo(
        string Name, ITypeSymbol Type, string DisplayType,
        ImmutableArray<string> TypeArguments, ImmutableDictionary<string, TypedConstant> Arguments)
    {
        public string? ImmutableContainerType =>
            DisplayType.StartsWith(ImmutableContainerHead)
                ? DisplayType.Substring(
                    ImmutableContainerHead.Length,
                    DisplayType.IndexOf('<', ImmutableContainerHead.Length) - ImmutableContainerHead.Length)
                : null;

        private const string ImmutableContainerHead = "global::System.Collections.Immutable.Immutable";

        public PropertyInfo(string name, ITypeSymbol symbol, IEnumerable<AttributeData> attributes)
            : this(name, symbol, GetDisplayType(symbol),
                symbol is INamedTypeSymbol namedSymbol
                    ? [..namedSymbol.TypeArguments.Select(a => a.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))]
                    : ImmutableArray<string>.Empty,
                attributes
                    .FirstOrDefault(data =>
                        data!.AttributeClass!.ToDisplayString() == "Sia.SiaAttribute")
                    ?.NamedArguments.ToImmutableDictionary()
                        ?? ImmutableDictionary<string, TypedConstant>.Empty) {}

        public T GetArgument<T>(string name, in T defaultValue)
            => Arguments.TryGetValue(name, out var value)
                ? (T)value.Value! : defaultValue;
    }

    private record CodeGenerationInfo(
        INamedTypeSymbol Component,
        TypeDeclarationSyntax Declaration,
        ImmutableArray<TypeDeclarationSyntax> ParentTypes,
        PropertyInfo Property);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterPostInitializationOutput(static context => {
            context.AddSource("SiaAttribute.g.cs",
                SourceText.From(SiaPropertyAttributeSource, Encoding.UTF8));
        });

        var properties = context.SyntaxProvider.ForAttributeWithMetadataName(
            SiaPropertyAttributeName,
            static (node, _) => node is PropertyDeclarationSyntax or VariableDeclaratorSyntax or ParameterSyntax,
            static (syntax, _) => GetProperty(syntax))
            .Where(static info => info != null)
            .Select(static (info, _) => info!)
            .Collect();

        context.RegisterSourceOutput(properties, static (context, infos) => {
            foreach (var group in infos.GroupBy(static info => info.Component, SymbolEqualityComparer.Default)) {
                var info = group.First();
                var component = info.Declaration;
                var name = component.Identifier.Text;
                var parameters = component.TypeParameterList;

                using var source = CreateFileSource(out var builder);
                using (GenerateInNamespace(source, info.Component.ContainingNamespace))
                using (GenerateInPartialTypes(source, info.ParentTypes.Append(component))) {
                    GenerateViewMainDecl(source, name, parameters);
                    foreach (var member in group) {
                        source.WriteLine();
                        GenerateProperty(source, member.Property, name, parameters);
                    }
                }
                var fileName = GenerateFileName(info.Component.ContainingNamespace, info.ParentTypes, component, "Properties");
                context.AddSource(fileName, builder.ToString());
            }
        });
    }

    private static CodeGenerationInfo? GetProperty(GeneratorAttributeSyntaxContext syntax)
    {
        if (syntax.TargetNode.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not { } component
            || !component.Modifiers.Any(SyntaxKind.PartialKeyword)
            || syntax.TargetSymbol.ContainingType is not { TypeKind: TypeKind.Struct } type) {
            return null;
        }

        var memberType = syntax.TargetSymbol switch {
            IPropertySymbol { IsStatic: false, GetMethod: not null, SetMethod.IsInitOnly: false } property => property.Type,
            IFieldSymbol { IsStatic: false, IsReadOnly: false } field => field.Type,
            IParameterSymbol parameter when syntax.TargetNode.Parent?.Parent is RecordDeclarationSyntax
                && !type.IsReadOnly => parameter.Type,
            _ => null
        };
        if (memberType == null) return null;

        var parents = GetParentTypes(component);
        if (parents.Any(static parent => !parent.Modifiers.Any(SyntaxKind.PartialKeyword))) return null;

        return new(type, component, parents,
            new(syntax.TargetSymbol.Name, memberType, syntax.Attributes));
    }

    private static string GetComponentType(string name, TypeParameterListSyntax? parameters)
        => parameters == null ? name
            : $"{name}<{string.Join(", ", parameters.Parameters.Select(static p => p.Identifier.Text))}>";

    private static string Identifier(string name)
        => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;

    public static void GenerateProperty(
        IndentedTextWriter source, PropertyInfo info,
        string componentType, TypeParameterListSyntax? componentTypeParams = null,
        List<string>? generatedCommands = null)
    {
        if (info.GetArgument("NoCommands", false)) {
            return;
        }
        var component = GetComponentType(componentType, componentTypeParams);
        if (info.GetArgument("GenerateSetCommand", true)) {
            GenerateSetCommand(source, info, component);

            source.WriteLine();
            GenerateViewProperty(source, info, component);

            generatedCommands?.Add("Set" + info.Name);
        }

        if (info.GetArgument<string?>("Item", null) is not { } itemName
            || info.ImmutableContainerType is not { } immutableType) return;

        string valueType;
        switch (immutableType) {
            case "Dictionary":
                var keyType = info.TypeArguments[0];
                valueType = info.TypeArguments[1];

                if (info.GetArgument("GenerateAddItemCommand", true)) {
                    source.WriteLine();
                    var command = "Add" + itemName;
                    generatedCommands?.Add(command);
                    GenerateImmutableContainerCommand(
                        source, info, component, command,
                        $"{keyType} Key, {valueType} Value",
                        ".Add(Key, Value);");
                    source.WriteLine();
                    GenerateImmutableContainerViewMethods(
                        source, component, command,
                        $"{keyType} key, {valueType} value",
                        "key, value");
                }
                if (info.GetArgument("GenerateSetItemCommand", true)) {
                    source.WriteLine();
                    var command = "Set" + itemName;
                    generatedCommands?.Add(command);
                    GenerateImmutableContainerCommand(
                        source, info, component, command,
                        $"{keyType} Key, {valueType} Value",
                        ".SetItem(Key, Value);");
                    source.WriteLine();
                    GenerateImmutableContainerViewMethods(
                        source, component, command,
                        $"{keyType} key, {valueType} value",
                        "key, value");
                }
                if (info.GetArgument("GenerateRemoveItemCommand", true)) {
                    source.WriteLine();
                    var command = "Remove" + itemName;
                    generatedCommands?.Add(command);
                    GenerateImmutableContainerCommand(
                        source, info, component, command,
                        $"{keyType} Key",
                        ".Remove(Key);");
                    source.WriteLine();
                    GenerateImmutableContainerViewMethods(
                        source, component, command,
                        $"{keyType} key",
                        "key");
                }
                break;

            case "Queue":
                valueType = info.TypeArguments[0];

                if (info.GetArgument("GenerateAddItemCommand", true)) {
                    source.WriteLine();
                    var command = "Enqueue" + itemName;
                    generatedCommands?.Add(command);
                    GenerateImmutableContainerCommand(
                        source, info, component, command,
                        $"{valueType} Value",
                        ".Enqueue(Value);");
                    source.WriteLine();
                    GenerateImmutableContainerViewMethods(
                        source, component, command,
                        $"{valueType} value",
                        "value");
                }
                break;

            case "Stack":
                valueType = info.TypeArguments[0];

                if (info.GetArgument("GenerateAddItemCommand", true)) {
                    source.WriteLine();
                    var command = "Push" + itemName;
                    generatedCommands?.Add(command);
                    GenerateImmutableContainerCommand(
                        source, info, component, command,
                        $"{valueType} Value",
                        ".Push(Value);");
                    source.WriteLine();
                    GenerateImmutableContainerViewMethods(
                        source, component, command,
                        $"{valueType} value",
                        "value");
                }
                break;

            case "HashSet":
            case "List":
            case "Array":
                valueType = info.TypeArguments[0];
                if (info.GetArgument("GenerateAddItemCommand", true)) {
                    source.WriteLine();
                    var command = "Add" + itemName;
                    generatedCommands?.Add(command);
                    GenerateImmutableContainerCommand(
                        source, info, component, command,
                        $"{valueType} Value",
                        ".Add(Value);");
                    source.WriteLine();
                    GenerateImmutableContainerViewMethods(
                        source, component, command,
                        $"{valueType} value",
                        "value");
                }
                if (immutableType != "HashSet" && info.GetArgument("GenerateSetItemCommand", true)) {
                    source.WriteLine();
                    var command = "Set" + itemName;
                    generatedCommands?.Add(command);
                    GenerateImmutableContainerCommand(
                        source, info, component, command,
                        $"int Index, {valueType} Value",
                        ".SetItem(Index, Value);");
                    source.WriteLine();
                    GenerateImmutableContainerViewMethods(
                        source, component, command,
                        $"int index, {valueType} value",
                        "index, value");
                }
                if (info.GetArgument("GenerateRemoveItemCommand", true)) {
                    source.WriteLine();
                    var command = "Remove" + itemName;
                    generatedCommands?.Add(command);
                    GenerateImmutableContainerCommand(
                        source, info, component, command,
                        $"{valueType} Value",
                        ".Remove(Value);");
                    source.WriteLine();
                    GenerateImmutableContainerViewMethods(
                        source, component, command,
                        $"{valueType} value",
                        "value");
                }
                break;
        }
    }

    private static void GenerateSetCommand(
        IndentedTextWriter source, PropertyInfo info, string component)
    {
        var member = Identifier(info.Name);
        var commandName = "Set" + info.Name;

        source.Write("public readonly record struct ");
        source.Write(commandName);
        source.Write('(');
        source.Write(info.DisplayType);
        source.WriteLine(" Value)");
        source.Write("    : global::Sia.IReconstructableCommand<");
        source.Write(commandName);
        source.Write(">, global::Sia.IPureCommand<");
        source.Write(component);
        source.Write(">, global::Sia.IPropertyCommand<");
        source.Write(info.DisplayType);
        source.WriteLine('>');
        source.WriteLine('{');
        source.Indent++;

        source.Write("public static string PropertyName => \"");
        source.Write(info.Name);
        source.WriteLine("\";");

        source.Write("public static ");
        source.Write(commandName);
        source.WriteLine(" ReconstructFromCurrentState(global::Sia.Entity entity)");
        source.Indent++;
        source.Write("=> new(entity.Get<");
        source.Write(component);
        source.Write(">().");
        source.Write(member);
        source.WriteLine(");");
        source.Indent--;

        GenerateExecute(source, info, component, "Execute(ref component);");

        source.Write("public void Execute(ref ");
        source.Write(component);
        source.WriteLine(" component)");
        source.Indent++;
        source.Write("=> component.");
        source.Write(member);
        source.WriteLine(" = Value;");
        source.Indent--;

        source.Indent--;
        source.WriteLine("}");
    }

    private static void GenerateImmutableContainerCommand(
        IndentedTextWriter source, PropertyInfo info,
        string component, string commandName, string arguments, string call)
    {
        source.Write("public readonly record struct ");
        source.Write(commandName);
        source.Write('(');
        source.Write(arguments);
        source.Write(") : global::Sia.ICommand<");
        source.Write(component);
        source.WriteLine('>');
        source.WriteLine('{');
        source.Indent++;

        var member = Identifier(info.Name);
        GenerateExecute(source, info, component, $"component.{member} = component.{member}{call}");

        source.Indent--;
        source.WriteLine("}");
    }

    private static void GenerateExecute(IndentedTextWriter source, PropertyInfo info, string component, string write)
    {
        source.WriteLine("public void Execute(global::Sia.World _, global::Sia.Entity target)");
        source.WriteLine($"    => Execute(_, target, ref target.Get<{component}>());");
        source.WriteLine($"public void Execute(global::Sia.World _, global::Sia.Entity target, ref {component} component)");
        if (!info.GetArgument("InjectContext", false)) {
            source.WriteLine($"    => {write}");
            return;
        }

        source.WriteLine("{");
        source.Indent++;
        source.WriteLine("var previous = global::Sia.Context<global::Sia.Entity>.Current;");
        source.WriteLine("global::Sia.Context<global::Sia.Entity>.Current = target;");
        source.WriteLine("try {");
        source.WriteLine($"    {write}");
        source.WriteLine("}");
        source.WriteLine("finally {");
        source.WriteLine("    global::Sia.Context<global::Sia.Entity>.Current = previous;");
        source.WriteLine("}");
        source.Indent--;
        source.WriteLine("}");
    }

    public static void GenerateViewMainDecl(
        IndentedTextWriter source, string componentType, TypeParameterListSyntax? componentTypeParams = null)
    {
        var component = GetComponentType(componentType, componentTypeParams);
        source.WriteLine("public readonly ref partial struct View(global::Sia.Entity entity, global::Sia.World world = null)");
        source.WriteLine("{");
        source.Indent++;
        source.WriteLine("private readonly global::Sia.Entity _entity = entity;");
        source.WriteLine("private readonly global::Sia.World _world = world ?? entity.Host?.World ?? throw new global::System.InvalidOperationException(\"The entity is not attached to a world.\");");
        source.WriteLine();
        source.WriteLine("public readonly global::Sia.World GetWorld() => _world;");
        source.WriteLine("/// <summary>Borrow the current component until the next structural change. Direct writes bypass commands and notifications.</summary>");
        source.WriteLine($"public readonly ref {component} GetRef() => ref _entity.Get<{component}>();");
        source.Indent--;
        source.WriteLine("}");
    }

    private static void GenerateViewProperty(
        IndentedTextWriter source, PropertyInfo info, string component)
    {
        var member = Identifier(info.Name);
        source.WriteLine("public readonly ref partial struct View");
        source.WriteLine("{");
        source.Indent++;

        source.Write("public ");
        source.Write(info.DisplayType);

        source.Write(" ");
        source.Write(member);
        source.WriteLine(" {");

        source.Indent++;
        source.Write("get => GetRef().");
        source.Write(member);
        source.WriteLine(';');

        source.Write("set => _world.Execute(_entity, new ");
        source.Write(component);
        source.Write(".Set");
        source.Write(info.Name);
        source.WriteLine("(value));");

        source.Indent--;
        source.WriteLine("}");

        source.Indent--;
        source.WriteLine("}");
    }

    private static void GenerateImmutableContainerViewMethods(
        IndentedTextWriter source, string component,
        string commandName, string arguments, string parameters)
    {
        source.WriteLine("public readonly ref partial struct View");
        source.WriteLine("{");
        source.Indent++;

        source.Write("public void ");
        source.Write(commandName);
        source.Write('(');
        source.Write(arguments);
        source.WriteLine(')');

        source.Indent++;
        source.Write("=> _world.Execute(_entity, new ");
        source.Write(component);
        source.Write(".");
        source.Write(commandName);
        source.Write('(');
        source.Write(parameters);
        source.WriteLine("));");
        source.Indent--;

        source.Indent--;
        source.WriteLine("}");
    }
}

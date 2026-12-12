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
internal partial class SiaPropertyGenerator : IIncrementalGenerator
{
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
        if (!FindParentNode<TypeDeclarationSyntax>(syntax.TargetNode, out var component)
            || component is null || !component.Modifiers.Any(SyntaxKind.PartialKeyword)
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
        if (info.GetArgument("NoCommands", false)) return;

        var component = GetComponentType(componentType, componentTypeParams);
        if (info.GetArgument("GenerateSetCommand", true)) {
            var command = "Set" + info.Name;
            generatedCommands?.Add(command);
            GenerateSetter(source, info, component, command);
        }

        if (info.GetArgument<string?>("Item", null) is not { } item
            || info.ImmutableContainerType is not { } container) return;

        var add = info.GetArgument("GenerateAddItemCommand", true);
        var set = info.GetArgument("GenerateSetItemCommand", true);
        var remove = info.GetArgument("GenerateRemoveItemCommand", true);
        var types = info.TypeArguments;
        switch (container) {
            case "Dictionary":
                if (add) GenerateItem("Add", (types[0], "Key"), (types[1], "Value"));
                if (set) GenerateItem("Set", (types[0], "Key"), (types[1], "Value"));
                if (remove) GenerateItem("Remove", (types[0], "Key"));
                break;
            case "Queue":
                if (add) GenerateItem("Enqueue", (types[0], "Value"));
                break;
            case "Stack":
                if (add) GenerateItem("Push", (types[0], "Value"));
                break;
            case "HashSet":
            case "List":
            case "Array":
                if (add) GenerateItem("Add", (types[0], "Value"));
                if (set && container != "HashSet") GenerateItem("Set", ("int", "Index"), (types[0], "Value"));
                if (remove) GenerateItem("Remove", (types[0], "Value"));
                break;
        }

        void GenerateItem(string action, params (string Type, string Name)[] args)
        {
            var command = action + item;
            generatedCommands?.Add(command);
            var operation = action == "Set" ? "SetItem" : action;
            var member = Identifier(info.Name);
            var fields = string.Join(", ", args.Select(static a => $"{a.Type} {a.Name}"));
            var values = string.Join(", ", args.Select(static a => a.Name));
            var parameters = string.Join(", ", args.Select(static a => $"{a.Type} {a.Name.ToLowerInvariant()}"));
            var arguments = values.ToLowerInvariant();

            source.WriteLine();
            source.WriteLine($"public readonly record struct {command}({fields}) : global::Sia.ICommand<{component}>");
            source.WriteLine("{");
            source.Indent++;
            GenerateExecute(source, info, component, $"component.{member} = component.{member}.{operation}({values});");
            source.Indent--;
            source.WriteLine("}");

            source.WriteLine();
            source.WriteLine("public readonly ref partial struct View");
            source.WriteLine("{");
            source.Indent++;
            source.WriteLine($"public void {command}({parameters})");
            source.WriteLine($"    => _world.Execute(_entity, new {component}.{command}({arguments}));");
            source.Indent--;
            source.WriteLine("}");
        }
    }

    private static void GenerateSetter(IndentedTextWriter source, PropertyInfo info, string component, string command)
    {
        var member = Identifier(info.Name);
        source.WriteLine($"public readonly record struct {command}({info.DisplayType} Value)");
        source.WriteLine($"    : global::Sia.IReconstructableCommand<{command}>, global::Sia.IPureCommand<{component}>, global::Sia.IPropertyCommand<{info.DisplayType}>");
        source.WriteLine("{");
        source.Indent++;
        source.WriteLine($"public static string PropertyName => \"{info.Name}\";");
        source.WriteLine($"public static {command} ReconstructFromCurrentState(global::Sia.Entity entity)");
        source.WriteLine($"    => new(entity.Get<{component}>().{member});");
        GenerateExecute(source, info, component, "Execute(ref component);");
        source.WriteLine($"public void Execute(ref {component} component)");
        source.WriteLine($"    => component.{member} = Value;");
        source.Indent--;
        source.WriteLine("}");

        source.WriteLine();
        source.WriteLine("public readonly ref partial struct View");
        source.WriteLine("{");
        source.Indent++;
        source.WriteLine($"public {info.DisplayType} {member} {{");
        source.WriteLine($"    get => GetRef().{member};");
        source.WriteLine($"    set => _world.Execute(_entity, new {component}.{command}(value));");
        source.WriteLine("}");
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
}

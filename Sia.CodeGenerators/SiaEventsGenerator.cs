using System.CodeDom.Compiler;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using static Sia.CodeGenerators.Common;

namespace Sia.CodeGenerators;

[Generator]
internal partial class SiaEventsGenerator : IIncrementalGenerator
{
    private record CodeGenerationInfo(
        INamespaceSymbol Namespace,
        TypeDeclarationSyntax ComponentType,
        ImmutableArray<TypeDeclarationSyntax> ParentTypes,
        ImmutableArray<INamedTypeSymbol> EventTypes);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterPostInitializationOutput(static context => {
            context.AddSource("SiaEventsAttribute.g.cs",
                SourceText.From(SiaEventsAttributeSource, Encoding.UTF8));
        });

        var codeGenInfos = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                SiaEventsAttributeName,
                static (syntaxNode, _) =>
                    ((TypeDeclarationSyntax)syntaxNode).Modifiers.Any(SyntaxKind.PartialKeyword),
                static (syntax, _) =>
                    (syntax, parentTypes: GetParentTypes(syntax.TargetNode)))
            .Select(static (t, token) => {
                var (syntax, parentTypes) = t;
                var model = syntax.SemanticModel;
                var targetType = (TypeDeclarationSyntax)syntax.TargetNode;
                var targetSymbol = model.GetDeclaredSymbol(targetType, token)!;

                static IEnumerable<INamedTypeSymbol> GetEventTypes(INamedTypeSymbol symbol)
                    => symbol.GetTypeMembers().Where(IsValidEventType);

                return new CodeGenerationInfo(
                    Namespace: syntax.TargetSymbol.ContainingNamespace,
                    ComponentType: targetType,
                    ParentTypes: parentTypes,
                    EventTypes: [..GetEventTypes(targetSymbol)]);
            });

        context.RegisterSourceOutput(codeGenInfos, static (context, info) => {
            using var source = CreateFileSource(out var builder);

            using (GenerateInNamespace(source, info.Namespace)) {
                using (GenerateInPartialTypes(source, info.ParentTypes)) {
                    using (GenerateInComponentType(source, info.ComponentType)) {
                        GenerateEventTypesProperty(source, info.EventTypes);
                        source.WriteLine();
                        GenerateHandleEventTypesMethod(source, info.EventTypes);
                    }
                }
            }

            var fileName = GenerateFileName(info.Namespace, info.ParentTypes, info.ComponentType, "Events");
            context.AddSource(fileName, builder.ToString());
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidEventType(INamedTypeSymbol symbol)
        => symbol is { DeclaredAccessibility: Accessibility.Public, IsAbstract: false }
           && symbol.AllInterfaces.Any(t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Sia.IEvent");

    private static EnclosingDisposable GenerateInComponentType(IndentedTextWriter source, TypeDeclarationSyntax componentType)
    {
        switch (componentType.Kind()) {
            case SyntaxKind.StructDeclaration:
                source.Write("partial struct ");
                break;
            case SyntaxKind.RecordStructDeclaration:
                source.Write("partial record struct ");
                break;
            case SyntaxKind.ClassDeclaration:
                source.Write("partial class ");
                break;
            case SyntaxKind.RecordDeclaration:
                source.Write("partial record ");
                break;
            default:
                throw new InvalidDataException("Invalid component type");
        }
        WriteType(source, componentType);
        source.Write(" : global::Sia.IEventUnion<");
        WriteType(source, componentType);
        source.WriteLine(">");
        source.WriteLine("{");
        source.Indent++;
        return new EnclosingDisposable(source, 1);
    }

    public static void GenerateEventTypesProperty(
        IndentedTextWriter source, ImmutableArray<INamedTypeSymbol> eventTypes)
    {
        source.WriteLine("public static global::Sia.ITypeUnion StaticEventTypes { get; }");
        source.Indent++;
        source.Write("= new global::Sia.TypeUnion(");

        source.Write(string.Join(", ", eventTypes.Select(static type => $"typeof({GetDisplayType(type)})")));
        source.WriteLine(");");
        source.Indent--;

        source.WriteLine("public global::Sia.ITypeUnion EventTypes => StaticEventTypes;");
    }

    public static void GenerateHandleEventTypesMethod(
        IndentedTextWriter source, ImmutableArray<INamedTypeSymbol> eventTypes)
    {
        source.WriteLine("public static void HandleEventTypes(global::Sia.IGenericTypeHandler<global::Sia.IEvent> handler)");
        source.WriteLine("{");
        source.Indent++;

        foreach (var eventType in eventTypes) {
            source.Write("handler.Handle<");
            source.Write(GetDisplayType(eventType));
            source.WriteLine(">();");
        }

        source.Indent--;
        source.WriteLine("}");
    }
}

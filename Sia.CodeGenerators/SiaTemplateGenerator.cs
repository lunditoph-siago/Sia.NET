using System.Text;
using System.Diagnostics;
using System.CodeDom.Compiler;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using static Sia.CodeGenerators.Common;
using static Sia.CodeGenerators.SiaPropertyGenerator;

namespace Sia.CodeGenerators;

[Generator]
public sealed partial class SiaTemplateGenerator : IIncrementalGenerator
{
    private record CodeGenerationInfo(
        INamespaceSymbol Namespace,
        ImmutableArray<TypeDeclarationSyntax> ParentTypes,
        TypeDeclarationSyntax TemplateType, string? TypeConstraints,
        string ComponentName,
        ImmutableArray<PropertyInfo> Properties,
        bool Immutable);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterPostInitializationOutput(static context => {
            context.AddSource("SiaTemplateAttribute.g.cs",
                SourceText.From(SiaTemplateAttributeSource, Encoding.UTF8));
            context.AddSource("SiaIgnoreAttribute.g.cs",
                SourceText.From(SiaIgnoreAttributeSource, Encoding.UTF8));
        });

        var codeGenInfos = context.SyntaxProvider.ForAttributeWithMetadataName(
            SiaTemplateAttributeName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (syntax, _) => {
                var targetType = (TypeDeclarationSyntax)syntax.TargetNode;
                var targetSymbol = (INamedTypeSymbol)syntax.TargetSymbol;
                var templateAttr = syntax.Attributes[0];

                return new CodeGenerationInfo(
                    Namespace: targetSymbol.ContainingNamespace,
                    ParentTypes: GetParentTypes(targetType),
                    TemplateType: targetType,
                    TypeConstraints:
                        targetType.TypeParameterList != null
                            ? GetTypeConstraints(targetSymbol) : null,
                    ComponentName: templateAttr.ConstructorArguments[0].Value as string
                        ?? throw new InvalidDataException("Invalid attribute"),
                    Properties: GetPublicDataMembers(targetSymbol)
                        .Where(static member => !member.Symbol.GetAttributes().Any(static attr =>
                            attr.AttributeClass?.ToDisplayString() == SiaIgnoreAttributeName))
                        .Select(static member => new PropertyInfo(member.Symbol.Name, member.Type, member.Symbol.GetAttributes()))
                        .ToImmutableArray(),
                    Immutable: templateAttr.NamedArguments.Any(
                        p => p.Key == "Immutable" && (bool)p.Value.Value! == true)
                );
            });

        context.RegisterSourceOutput(codeGenInfos, static (context, info) => {
            using var source = CreateFileSource(out var builder);

            using (GenerateInNamespace(source, info.Namespace)) {
                using (GenerateInPartialTypes(source, info.ParentTypes)) {
                    using (GenerateInComponentType(source, info)) {
                        var templateType = info.TemplateType;
                        var compName = info.ComponentName;
                        var properties = info.Properties;
                        var commands = new List<string>();

                        GenerateConstructor(source, templateType, compName, properties);

                        source.WriteLine();
                        GenerateConstructMethod(source, templateType, compName, properties);

                        if (!info.Immutable) {
                            source.WriteLine();

                            GenerateResetCommand(source,
                                templateType: templateType,
                                componentName: compName);

                            if (properties.Length != 0) {
                                source.WriteLine();
                                SiaPropertyGenerator.GenerateViewMainDecl(
                                    source, compName, templateType.TypeParameterList);

                                foreach (var prop in properties) {
                                    source.WriteLine();
                                    SiaPropertyGenerator.GenerateProperty(
                                        source, prop, compName, templateType.TypeParameterList, commands);
                                }
                            }
                        }

                        source.WriteLine();
                        GenerateHandleCommandTypesMethod(source, templateType, compName, commands);
                    }
                }
            }

            Debug.Assert(source.Indent == 0);
            var fileName = GenerateFileName(info.Namespace, info.ParentTypes, info.TemplateType, "Template");
            context.AddSource(fileName, builder.ToString());
        });
    }

    private static EnclosingDisposable GenerateInComponentType(
        IndentedTextWriter source, CodeGenerationInfo info)
    {
        var templateType = info.TemplateType;
        var properties = info.Properties;
        var immutable = info.Immutable;

        source.Write(immutable
            ? "public readonly partial record struct "
            : "public partial record struct ");
        source.Write(info.ComponentName);
        WriteTypeParameters(source, templateType);
        source.WriteLine("(");
        source.Indent++;

        var index = 0;
        var lastIndex = properties.Length - 1;

        foreach (var prop in properties) {
            source.Write(prop.DisplayType);
            source.Write(" ");
            source.Write(prop.Name);

            if (index != lastIndex) {
                source.WriteLine(", ");
            }
            index++;
        }

        source.Write(") : global::Sia.IGeneratedByTemplate<");
        source.Write(info.ComponentName);
        WriteTypeParameters(source, templateType);
        source.Write(", ");
        source.Write(templateType.Identifier.ToString());
        WriteTypeParameters(source, templateType);
        source.WriteLine(">");
        if (info.TypeConstraints != null) {
            source.WriteLine(info.TypeConstraints);
        }
        source.Indent--;

        source.WriteLine("{");
        source.Indent++;

        return new EnclosingDisposable(source, 1);
    }

    private static void GenerateConstructor(
        IndentedTextWriter source, TypeDeclarationSyntax templateType, string componentName, ImmutableArray<PropertyInfo> properties)
    {
        source.Write("public ");
        source.Write(componentName);
        source.Write("(");
        WriteType(source, templateType);
        source.WriteLine(" template)");
        source.Indent++;
        source.WriteLine(": this(");
        source.Indent++;

        var index = 0;
        var lastIndex = properties.Length - 1;

        foreach (var prop in properties) {
            source.Write(prop.Name);
            source.Write(": template.");
            source.Write(prop.Name);

            if (index != lastIndex) {
                source.WriteLine(",");
            }
            index++;
        }

        source.WriteLine(") {}");
        source.Indent -= 2;
    }

    private static void GenerateConstructMethod(
        IndentedTextWriter source, TypeDeclarationSyntax templateType, string compName, ImmutableArray<PropertyInfo> properties)
    {
        source.Write("public static void Construct(");
        WriteType(source, templateType);
        source.Write(" template, out ");
        source.Write(compName);
        WriteTypeParameters(source, templateType);
        source.WriteLine(" component)");
        source.Indent++;
        source.WriteLine("=> component = new(template);");
        source.Indent--;
    }

    private static void GenerateResetCommand(
        IndentedTextWriter source, TypeDeclarationSyntax templateType, string componentName)
    {
        source.Write("public readonly record struct Reset(");
        WriteType(source, templateType);
        source.WriteLine(" Value) : global::Sia.ICommand");
        source.WriteLine("{");
        source.Indent++;

        source.WriteLine("public void Execute(global::Sia.World _, global::Sia.Entity target)");
        source.Indent++;
        source.Write("=> target.Get<");
        source.Write(componentName);
        WriteTypeParameters(source, templateType);
        source.WriteLine(">() = new(Value);");
        source.Indent--;

        source.Indent--;
        source.WriteLine("}");
    }

    private static void GenerateHandleCommandTypesMethod(
        IndentedTextWriter source, TypeDeclarationSyntax templateType, string componentName, List<string> commands)
    {
        source.Write("public static void HandleCommandTypes(global::Sia.IGenericTypeHandler<global::Sia.ICommand<");
        source.Write(componentName);
        WriteTypeParameters(source, templateType);
        source.WriteLine(">> handler)");

        source.WriteLine("{");
        source.Indent++;

        foreach (var command in commands) {
            source.Write("handler.Handle<");
            source.Write(command);
            source.WriteLine(">();");
        }

        source.Indent--;
        source.WriteLine("}");
    }
}

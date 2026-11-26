using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UnrealSharp.Editor;

internal static class SourceCodeNavigation
{
    public static Location? FindDeclaration(Compilation compilation, string typeName, string? propertyName)
    {
        // Search the defining assembly, not its references: different projects can contain the same type name.
        INamedTypeSymbol? type = compilation.Assembly.GetTypeByMetadataName(typeName);
        if (type is null)
        {
            return null;
        }

        return propertyName is null ? FindClassDeclaration(type) : FindPropertyDeclaration(type, propertyName);
    }

    private static Location? FindClassDeclaration(INamedTypeSymbol type)
    {
        // A partial class can span several files. Prefer the declaration that exposes it to Unreal.
        foreach (AttributeData attribute in type.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != "UnrealSharp.Attributes.UClassAttribute")
            {
                continue;
            }

            if (attribute.ApplicationSyntaxReference?.GetSyntax().FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } declaration)
            {
                return declaration.Identifier.GetLocation();
            }
        }

        foreach (SyntaxReference reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is TypeDeclarationSyntax declaration)
            {
                return declaration.Identifier.GetLocation();
            }
        }

        return null;
    }

    private static Location? FindPropertyDeclaration(INamedTypeSymbol type, string propertyName)
    {
        IPropertySymbol? property = type.GetMembers(propertyName).OfType<IPropertySymbol>().FirstOrDefault();
        // UnrealSharp can generate the implementation of a partial property.
        IPropertySymbol? definition = property?.PartialDefinitionPart ?? property;
        return definition?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is PropertyDeclarationSyntax declaration
            ? declaration.Identifier.GetLocation()
            : null;
    }
}

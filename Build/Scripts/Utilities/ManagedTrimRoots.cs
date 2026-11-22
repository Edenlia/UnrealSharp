using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Xml.Linq;

namespace UnrealSharp.Automation.Utilities;

/// <summary>
/// Builds linker roots for the members that native code and the managed runtime reach by name.
/// The rules read the attributes that UHT glue and the UnrealSharp source generators already emit, so
/// source and installed plugin builds produce the same roots without loading the assemblies.
/// </summary>
/// <remarks>
/// Native code resolves the managed type of every UObject class, enum, interface and delegate by its full name
/// and does not fall back to a base type, so those reflected types stay. Wrappers of native structs stay only
/// when managed code uses them. Members stay only when native code or the runtime calls them by name:
/// <list type="bullet">
/// <item>UObject constructors (<c>UnrealSharpObject.Create</c>), interface <c>Wrap</c>, and the constructor,
/// <c>ToNative</c> and fields of C#-defined structs (<c>UnmanagedCallbacks</c>).</item>
/// <item><c>Invoke_</c> event invokers, looked up on the type and its base types (<c>GetManagedMethod</c>).</item>
/// <item>Delegate wrappers, found by name and created with <c>Activator</c> (<c>TDelegateBase</c>).</item>
/// <item>Native callback tables, whose fields are enumerated during startup (<c>ExportedFunctionsManager</c>).</item>
/// <item>Module initializers, which register managed types with Unreal.</item>
/// <item>Hand-written UFunctions, UProperties and <c>UnmanagedCallersOnly</c> entry points.</item>
/// </list>
/// Everything else, most of all the generated wrappers for engine functions and properties that the game never
/// calls, is removed by the linker.
/// </remarks>
internal static class ManagedTrimRoots
{
    private const string AttributeNamespace = "UnrealSharp.Attributes.";
    private const string ClassAttribute = AttributeNamespace + "UClassAttribute";
    private const string StructAttribute = AttributeNamespace + "UStructAttribute";
    private const string EnumAttribute = AttributeNamespace + "UEnumAttribute";
    private const string InterfaceAttribute = AttributeNamespace + "UInterfaceAttribute";
    private const string MultiDelegateAttribute = AttributeNamespace + "UMultiDelegateAttribute";
    private const string SingleDelegateAttribute = AttributeNamespace + "USingleDelegateAttribute";
    private const string FunctionAttribute = AttributeNamespace + "UFunctionAttribute";
    private const string PropertyAttribute = AttributeNamespace + "UPropertyAttribute";
    private const string GeneratedFunctionAttribute = "UnrealSharp.Core.Attributes.GeneratedFunctionAttribute";
    private const string NativeCallbacksAttribute = "UnrealSharp.Binds.NativeCallbacksAttribute";
    private const string UnmanagedCallersOnlyAttribute = "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute";
    private const string DelegateWrapperSuffix = "__DelegateSignature";
    private const string InvokerPrefix = "Invoke_";

    /// <summary>Creates the <c>&lt;assembly&gt;</c> element of an ILLink descriptor for one assembly.</summary>
    /// <param name="metadata">The assembly's metadata.</param>
    /// <param name="wrapsNativeTypes">
    /// True for the engine bindings and UHT glue, whose reflected types wrap native types. Native code creates
    /// managed instances only of C#-defined structs (<c>UCSScriptStruct</c>), so a wrapper of a native struct is
    /// kept only when managed code uses it. Unused native structs then have no managed type, which
    /// <c>UScriptStruct.ManagedType</c> reports as null. Wrappers of native classes always stay: native code
    /// creates the managed object of every UObject it passes to managed code from the exact class name.
    /// </param>
    internal static XElement CreateAssemblyDescriptor(MetadataReader metadata, bool wrapsNativeTypes)
    {
        string AssemblyName = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        XElement Assembly = new("assembly", new XAttribute("fullname", AssemblyName));

        foreach (TypeDefinitionHandle Handle in metadata.TypeDefinitions)
        {
            TypeDefinition Definition = metadata.GetTypeDefinition(Handle);
            string Name = metadata.GetString(Definition.Name);
            string FullName = GetTypeName(metadata, Handle);

            if (Name == "<Module>")
            {
                // The module initializer registers the assembly's managed types with Unreal.
                Assembly.Add(new XElement("type", new XAttribute("fullname", FullName), new XAttribute("preserve", "all")));
                continue;
            }

            HashSet<string> Attributes = GetAttributeNames(metadata, Definition.GetCustomAttributes());
            bool IsClass = Attributes.Contains(ClassAttribute);
            bool IsStruct = Attributes.Contains(StructAttribute);
            bool InitializesStruct = IsStruct && !wrapsNativeTypes;
            bool IsInterface = Attributes.Contains(InterfaceAttribute);
            bool PreserveAll = Attributes.Contains(EnumAttribute)
                               || Attributes.Contains(NativeCallbacksAttribute)
                               || Attributes.Contains(MultiDelegateAttribute)
                               || Attributes.Contains(SingleDelegateAttribute)
                               || Name.EndsWith(DelegateWrapperSuffix, StringComparison.Ordinal);

            XElement Type = new("type", new XAttribute("fullname", FullName));
            if (PreserveAll)
            {
                Type.Add(new XAttribute("preserve", "all"));
                Assembly.Add(Type);
                continue;
            }

            // Struct values are copied field by field between native and managed memory.
            Type.Add(new XAttribute("preserve", InitializesStruct ? "fields" : "nothing"));

            SortedSet<string> Methods = new(StringComparer.Ordinal);
            foreach (MethodDefinitionHandle MethodHandle in Definition.GetMethods())
            {
                MethodDefinition Method = metadata.GetMethodDefinition(MethodHandle);
                string MethodName = metadata.GetString(Method.Name);
                if (((IsClass || InitializesStruct) && MethodName == ".ctor")
                    || (IsInterface && MethodName == "Wrap")
                    || (InitializesStruct && MethodName == "ToNative")
                    || MethodName.StartsWith(InvokerPrefix, StringComparison.Ordinal))
                {
                    Methods.Add(MethodName);
                    continue;
                }

                HashSet<string> MethodAttributes = GetAttributeNames(metadata, Method.GetCustomAttributes());
                if ((MethodAttributes.Contains(FunctionAttribute) && !MethodAttributes.Contains(GeneratedFunctionAttribute))
                    || MethodAttributes.Contains(UnmanagedCallersOnlyAttribute))
                {
                    Methods.Add(MethodName);
                }
            }

            foreach (string MethodName in Methods)
            {
                Type.Add(new XElement("method", new XAttribute("name", MethodName)));
            }

            foreach (PropertyDefinitionHandle PropertyHandle in Definition.GetProperties())
            {
                PropertyDefinition Property = metadata.GetPropertyDefinition(PropertyHandle);
                if (GetAttributeNames(metadata, Property.GetCustomAttributes()).Contains(PropertyAttribute))
                {
                    Type.Add(new XElement("property", new XAttribute("name", metadata.GetString(Property.Name))));
                }
            }

            if (!IsStruct)
            {
                foreach (FieldDefinitionHandle FieldHandle in Definition.GetFields())
                {
                    FieldDefinition Field = metadata.GetFieldDefinition(FieldHandle);
                    if (GetAttributeNames(metadata, Field.GetCustomAttributes()).Contains(PropertyAttribute))
                    {
                        Type.Add(new XElement("field", new XAttribute("name", metadata.GetString(Field.Name))));
                    }
                }
            }

            if (IsClass || InitializesStruct || IsInterface || Type.HasElements)
            {
                Assembly.Add(Type);
            }
            else if (!wrapsNativeTypes && HasStaticConstructor(metadata, Definition))
            {
                // Console objects register from static constructors that run through RunClassConstructor(typeof(T)).
                // Keep them whenever the type itself is kept.
                Assembly.Add(new XElement("type", new XAttribute("fullname", FullName), new XAttribute("required", "false"),
                    new XElement("method", new XAttribute("name", ".cctor"))));
            }
        }

        return Assembly;
    }

    /// <summary>Returns the value of an assembly-level <c>[AssemblyMetadata(key, value)]</c>, if present.</summary>
    internal static string? ReadAssemblyMetadata(MetadataReader metadata, string key)
    {
        foreach (CustomAttributeHandle Handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            if (GetAttributeName(metadata, Handle) != "System.Reflection.AssemblyMetadataAttribute")
            {
                continue;
            }

            BlobReader Arguments = metadata.GetBlobReader(metadata.GetCustomAttribute(Handle).Value);
            if (Arguments.ReadUInt16() == 1 && Arguments.ReadSerializedString() == key)
            {
                return Arguments.ReadSerializedString();
            }
        }

        return null;
    }

    private static string? GetAttributeName(MetadataReader metadata, CustomAttributeHandle handle)
    {
        EntityHandle Constructor = metadata.GetCustomAttribute(handle).Constructor;
        EntityHandle AttributeType = Constructor.Kind switch
        {
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)Constructor).GetDeclaringType(),
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)Constructor).Parent,
            _ => default,
        };

        if (AttributeType.Kind == HandleKind.TypeDefinition)
        {
            return GetTypeName(metadata, (TypeDefinitionHandle)AttributeType);
        }

        if (AttributeType.Kind == HandleKind.TypeReference)
        {
            TypeReference Reference = metadata.GetTypeReference((TypeReferenceHandle)AttributeType);
            return Qualify(metadata.GetString(Reference.Namespace), metadata.GetString(Reference.Name));
        }

        return null;
    }

    private static bool HasStaticConstructor(MetadataReader metadata, TypeDefinition definition) =>
        definition.GetMethods().Any(handle => metadata.GetString(metadata.GetMethodDefinition(handle).Name) == ".cctor");

    private static HashSet<string> GetAttributeNames(MetadataReader metadata, CustomAttributeHandleCollection handles) =>
        new(handles.Select(handle => GetAttributeName(metadata, handle)).OfType<string>(), StringComparer.Ordinal);

    private static string GetTypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        TypeDefinition Definition = metadata.GetTypeDefinition(handle);
        string Name = metadata.GetString(Definition.Name);
        TypeDefinitionHandle DeclaringType = Definition.GetDeclaringType();
        return DeclaringType.IsNil
            ? Qualify(metadata.GetString(Definition.Namespace), Name)
            : GetTypeName(metadata, DeclaringType) + "/" + Name;
    }

    private static string Qualify(string ns, string name) => string.IsNullOrEmpty(ns) ? name : ns + "." + name;
}

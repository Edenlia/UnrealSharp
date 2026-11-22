using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using UnrealSharp.Automation.Processes;
using UnrealSharp.Shared;

namespace UnrealSharp.Automation.Utilities;

/// <summary>
/// Trims the UnrealSharp engine bindings, the generated glue and opted-in game assemblies of a packaged game.
/// </summary>
/// <remarks>
/// The bindings and glue wrap every reflected engine type, function and property, while a game calls a small part
/// of them. Their reflected types and the members native code reaches by name are rooted
/// (<see cref="ManagedTrimRoots"/>); the linker keeps whatever else the rooted code and the untrimmed assemblies
/// reference. Game and plugin projects keep all their code unless they set
/// <c>&lt;UnrealSharpTrimAssembly&gt;true&lt;/UnrealSharpTrimAssembly&gt;</c>; a glue project can opt out with
/// <c>false</c>. The other UnrealSharp runtime assemblies are small and stay whole.
/// </remarks>
internal static class ManagedTrimmingUtilities
{
    internal const string TrimMetadataKey = "UnrealSharp.TrimAssembly";
    internal const string DescriptorFileName = "UnrealSharp.TrimRoots.xml";
    private const string BindingsAssembly = "UnrealSharp";
    private const string LinkProjectName = "UnrealSharpManagedTrim";

    // Native code reaches entry points by name and through reflection, so keep the optimizations that would
    // rewrite reachable bodies or interfaces off. Unresolved references are errors.
    private const string LinkerOptions = "--skip-unresolved false --deterministic "
        + "--disable-opt unreachablebodies --disable-opt overrideremoval --disable-opt unusedinterfaces "
        + "--disable-opt unusedtypechecks --disable-opt substitutefeatureguards";

    internal sealed record PublishedAssembly(string Path, string Name, bool Link);

    /// <summary>
    /// Reads the managed assemblies in a publish folder, decides which ones are trimmed and writes the root
    /// descriptor for them.
    /// </summary>
    internal static IReadOnlyList<PublishedAssembly> PrepareRoots(string publishFolder, string descriptorPath)
    {
        string GlueManifest = Path.Combine(publishFolder, AssemblyUtilities.MakeLoadOrderFileName(LoadOrderUtilities.GlueLoadOrderName));
        HashSet<string> GlueAssemblies = File.Exists(GlueManifest)
            ? new HashSet<string>(AssemblyUtilities.ReadLoadOrder(GlueManifest), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        XElement Descriptor = new("linker");
        Dictionary<string, PublishedAssembly> Assemblies = new(StringComparer.OrdinalIgnoreCase);
        foreach (string AssemblyPath in Directory.EnumerateFiles(publishFolder, "*.dll").Order(StringComparer.Ordinal))
        {
            using FileStream Stream = File.OpenRead(AssemblyPath);
            using PEReader Pe = new(Stream);
            if (!Pe.HasMetadata || !Pe.GetMetadataReader().IsAssembly)
            {
                continue;
            }

            MetadataReader Metadata = Pe.GetMetadataReader();
            string Name = Metadata.GetString(Metadata.GetAssemblyDefinition().Name);
            string? Preference = ManagedTrimRoots.ReadAssemblyMetadata(Metadata, TrimMetadataKey);
            bool WrapsNativeTypes = Name.Equals(BindingsAssembly, StringComparison.OrdinalIgnoreCase) || GlueAssemblies.Contains(Name);
            bool Link = Preference is not null ? bool.Parse(Preference) : WrapsNativeTypes;

            if (Link)
            {
                CorHeader Header = Pe.PEHeaders.CorHeader!;
                if (!Header.Flags.HasFlag(CorFlags.ILOnly) || Header.ManagedNativeHeaderDirectory.Size != 0)
                {
                    throw new InvalidDataException($"'{AssemblyPath}' is precompiled. Trim managed assemblies before ReadyToRun compilation.");
                }

                Descriptor.Add(ManagedTrimRoots.CreateAssemblyDescriptor(Metadata, WrapsNativeTypes));
            }

            if (!Assemblies.TryAdd(Name, new PublishedAssembly(AssemblyPath, Name, Link)))
            {
                throw new InvalidDataException($"Multiple published files have the assembly identity '{Name}' in '{publishFolder}'.");
            }
        }

        foreach (string Name in AssemblyUtilities.GetLoadOrdersInFolder(publishFolder))
        {
            if (!Assemblies.ContainsKey(Name))
            {
                throw new FileNotFoundException($"A load order refers to '{Name}', which was not published to '{publishFolder}'.");
            }
        }

        if (!Assemblies.Values.Any(assembly => assembly.Link))
        {
            throw new InvalidOperationException($"No managed assemblies in '{publishFolder}' are selected for trimming.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(descriptorPath)!);
        new XDocument(Descriptor).Save(descriptorPath);
        return Assemblies.Values.OrderBy(assembly => assembly.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Links the selected assemblies of a self-contained CoreCLR (hostfxr) publish in place. The framework, deps
    /// files, runtime configuration and load orders keep their layout. Run framework trimming afterwards, so the
    /// framework is trimmed against the linked assemblies.
    /// </summary>
    internal static void TrimPublishedAssemblies(string publishFolder, string workingFolder)
    {
        HashSet<string> FrameworkFiles = FrameworkTrimmingUtilities.ReadFrameworkAssemblies(
            Path.Combine(publishFolder, FrameworkTrimmingUtilities.HostAssemblyName + ".deps.json"));
        if (FrameworkFiles.Count == 0)
        {
            throw new InvalidDataException($"Managed trimming requires a self-contained .NET runtime in '{publishFolder}'.");
        }

        if (Directory.Exists(workingFolder))
        {
            Directory.Delete(workingFolder, recursive: true);
        }
        Directory.CreateDirectory(workingFolder);

        string DescriptorPath = Path.Combine(workingFolder, DescriptorFileName);
        string LinkedFolder = Path.Combine(workingFolder, "Linked");
        IReadOnlyList<PublishedAssembly> Assemblies = PrepareRoots(publishFolder, DescriptorPath);
        PublishedAssembly[] Linked = Assemblies.Where(assembly => assembly.Link).ToArray();
        LoggerUtilities.LogUnrealSharpInfo($"Trimming managed assemblies: {string.Join(", ", Linked.Select(assembly => assembly.Name))}.");

        string ProjectPath = Path.Combine(workingFolder, LinkProjectName + ".csproj");
        WriteLinkProject(ProjectPath, LinkedFolder, DescriptorPath, Assemblies, FrameworkFiles);
        using (DotnetProcess Linker = new())
        {
            Linker.StartInfo.WorkingDirectory = workingFolder;
            foreach (string Argument in new[] { "build", ProjectPath, "-t:LinkUnrealSharp", "--nologo",
                         // The generated project must not pick up settings meant for the user's projects.
                         "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                         "-p:ImportDirectoryPackagesProps=false" })
            {
                Linker.StartInfo.ArgumentList.Add(Argument);
            }
            Linker.StartProcess();
        }

        long Before = 0;
        long After = 0;
        foreach (PublishedAssembly Assembly in Linked)
        {
            string Output = Path.Combine(LinkedFolder, Path.GetFileName(Assembly.Path));
            if (!File.Exists(Output))
            {
                throw new FileNotFoundException($"The linker did not produce '{Assembly.Name}', which the package loads by name.", Output);
            }

            // deps.json and the load orders refer to every published assembly by its identity.
            if (System.Reflection.AssemblyName.GetAssemblyName(Output).FullName != System.Reflection.AssemblyName.GetAssemblyName(Assembly.Path).FullName)
            {
                throw new InvalidDataException($"The linked '{Output}' has a different assembly identity than '{Assembly.Path}'.");
            }

            long OriginalSize = new FileInfo(Assembly.Path).Length;
            long LinkedSize = new FileInfo(Output).Length;
            Before += OriginalSize;
            After += LinkedSize;
            File.Copy(Output, Assembly.Path, overwrite: true);

            string OriginalSymbols = Path.ChangeExtension(Assembly.Path, ".pdb");
            string LinkedSymbols = Path.ChangeExtension(Output, ".pdb");
            if (File.Exists(LinkedSymbols))
            {
                File.Copy(LinkedSymbols, OriginalSymbols, overwrite: true);
            }
            else if (File.Exists(OriginalSymbols))
            {
                // Symbols of the untrimmed assembly no longer match it.
                File.Delete(OriginalSymbols);
            }

            LoggerUtilities.LogUnrealSharpInfo($"Trimmed {Assembly.Name} from {OriginalSize:N0} to {LinkedSize:N0} bytes.");
        }

        LoggerUtilities.LogUnrealSharpInfo($"Trimmed {Linked.Length} managed assemblies from {Before / (1024.0 * 1024.0):F1} MiB to {After / (1024.0 * 1024.0):F1} MiB.");
        Directory.Delete(workingFolder, recursive: true);
    }

    private static void WriteLinkProject(string projectPath, string linkedFolder, string descriptorPath,
        IReadOnlyList<PublishedAssembly> assemblies, HashSet<string> frameworkFiles)
    {
        XElement Inputs = new("ItemGroup");
        foreach (PublishedAssembly Assembly in assemblies)
        {
            // The framework is trimmed separately, against the linked result, with the SDK's runtime settings.
            string Action = Assembly.Link ? "link" : frameworkFiles.Contains(Path.GetFileName(Assembly.Path)) ? "skip" : "copy";
            // Warnings in trimmed assemblies fail packaging. Assemblies kept whole are not changed, so their own
            // reflection (for example JSON serialization of game types) is reported once per assembly (IL2104).
            Inputs.Add(new XElement("UnrealSharpLinkInput", new XAttribute("Include", EscapeItem(Assembly.Path)),
                new XAttribute("TrimMode", Action), new XAttribute("TrimmerSingleWarn", Assembly.Link ? "false" : "true")));
            if (Action == "copy")
            {
                // Untrimmed game, plugin and runtime assemblies are kept whole, with everything they use.
                Inputs.Add(new XElement("UnrealSharpLinkRoot", new XAttribute("Include", Assembly.Name)));
            }
        }

        XElement Project = XElement.Parse(
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>{DotNetUtilities.Version}</TargetFramework>
                <!-- Imports the ILLink task of this SDK. -->
                <PublishTrimmed>true</PublishTrimmed>
                <EnableDefaultItems>false</EnableDefaultItems>
              </PropertyGroup>
              <Target Name="LinkUnrealSharp">
                <ILLink AssemblyPaths="@(UnrealSharpLinkInput)" RootAssemblyNames="@(UnrealSharpLinkRoot)"
                        RootDescriptorFiles="{EscapeItem(descriptorPath)}" OutputDirectory="{EscapeItem(linkedFolder)}"
                        TrimMode="skip" DefaultAction="skip" RemoveSymbols="false"
                        TreatWarningsAsErrors="true" WarningsNotAsErrors="IL2104" SingleWarn="false" ExtraArgs="{LinkerOptions}" />
              </Target>
            </Project>
            """);
        Project.Add(Inputs);
        Project.Save(projectPath);
    }

    private static string EscapeItem(string value) => string.Concat(value.Select(character =>
        "%$@();'?*".Contains(character) ? $"%{(int)character:X2}" : character.ToString()));
}

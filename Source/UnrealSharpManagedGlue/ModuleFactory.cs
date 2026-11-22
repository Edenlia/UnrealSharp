using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using UnrealSharp.Automation.Utilities;
using UnrealSharp.Shared;
using UnrealSharpManagedGlue.Utilities;

namespace UnrealSharpManagedGlue;

public static class ModuleFactory
{
    public static void Reset()
    {
        ModuleDependencies.Clear();
        ModuleDependenciesChanged = false;
    }

    private const string LegacyMergedAssemblyName = "_MergedEnginePlugin";
    private const string GlueUnitMetadata = "UnrealSharpGlueUnit";

    private static Dictionary<string, List<string>> ModuleDependencies = new();
    private static bool ModuleDependenciesChanged;

    internal static void Initialize()
    {
        ModuleDependencies = JsonUtilities.DeserializeObjectFromJson<Dictionary<string, List<string>>>(nameof(ModuleDependencies)) ?? new Dictionary<string, List<string>>();
        ModuleDependenciesChanged = false;
    }

    public static void SyncModuleProjects()
    {
        // Engine glue unit projects are fully generated. Rewriting identical text is a no-op.
        foreach (GlueUnit unit in GlueUnit.All)
            GenerateProject(unit.CsProjPath, unit.Modules.ToArray());

        // Project Source and Project Plugin modules retain their own, possibly user-edited, projects.
        foreach (ModuleInfo moduleInfo in ModuleUtilities.PackageToModuleInfo.Values.OrderBy(module => module.ModuleName, StringComparer.Ordinal))
        {
            if (!moduleInfo.Module.ShouldExportPackage() || moduleInfo.IsPartOfEngine || moduleInfo.IsEngineGlueUnit || moduleInfo.IsExtendingModule)
                continue;
            bool recentlyCreatedModule = false;
            if (!File.Exists(moduleInfo.CsProjPath))
            {
                GenerateProject(moduleInfo.CsProjPath, new[] { moduleInfo });
                recentlyCreatedModule = true;
            }

            List<string> dependencies = GetDependencies(new[] { moduleInfo }, moduleInfo.CsProjPath)
                .Select(dependency => dependency.CsProjPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (!recentlyCreatedModule && ModuleDependencies.TryGetValue(moduleInfo.ModuleName, out List<string>? existingDependencies) &&
                existingDependencies.OrderBy(path => path).SequenceEqual(dependencies.OrderBy(path => path)))
                continue;

            UpdateModuleDependencies(moduleInfo, dependencies);
            ModuleDependencies[moduleInfo.ModuleName] = dependencies;
            ModuleDependenciesChanged = true;
        }
    }

    internal static void SaveModuleDependencies()
    {
        if (!ModuleDependenciesChanged) return;
        JsonUtilities.SerializeObjectToJson(ModuleDependencies, nameof(ModuleDependencies));
        ModuleDependenciesChanged = false;
    }

    private static IEnumerable<ModuleInfo> GetDependencies(IEnumerable<ModuleInfo> modules, string projectPath) =>
        modules.SelectMany(module => module.Extensions.Prepend(module)).SelectMany(module => module.Dependencies)
            .Where(dependency => !dependency.IsPartOfEngine && !dependency.IsExtendingModule &&
                !string.Equals(dependency.CsProjPath, projectPath, StringComparison.OrdinalIgnoreCase))
            .Distinct();

    private static void UpdateModuleDependencies(ModuleInfo moduleInfo, List<string> dependencies)
    {
        // Existing generated projects keep user edits. Engine glue units are referenced as
        // assemblies, so building project glue never descends into the shared unit projects.
        GlueTarget target = GeneratorStatics.Target;
        XDocument project = XDocument.Load(moduleInfo.CsProjPath);
        project.Descendants("ProjectReference").Where(reference =>
            string.Equals(Path.GetFileNameWithoutExtension(((string?)reference.Attribute("Include") ?? "").Replace('\\', '/')),
                LegacyMergedAssemblyName, StringComparison.OrdinalIgnoreCase)).Remove();
        project.Root!.Elements("PropertyGroup").Elements("UnrealSharpReferencesMergedBindings").Remove();
        project.Descendants("Reference").Where(reference => reference.Attribute(GlueUnitMetadata) != null).Remove();
        project.Root.Elements("ItemGroup").Where(group => !group.HasElements).Remove();
        string[] units = dependencies.Where(target.IsUnitProject).Select(path => Path.GetFileNameWithoutExtension(path)!).ToArray();
        if (units.Length > 0) project.Root.Add(UnitReferences(units));
        GlueTarget.WriteIfChanged(moduleInfo.CsProjPath, project.ToString());

        List<KeyValuePair<string, string>> arguments = new()
        {
            new("ProjectPath", moduleInfo.CsProjPath),
        };
        foreach (string path in dependencies.Where(path => !target.IsUnitProject(path)))
            arguments.Add(new("Dependencies", path));
        if (!UnrealSharpAutomationUtilities.InvokeUnrealSharpAutomation("UpdateProjectDependencies", arguments))
            throw new InvalidOperationException("Failed to update UnrealSharp module dependencies.");
    }

    private static XElement UnitReferences(IEnumerable<string> units) => new("ItemGroup", units.OrderBy(unit => unit, StringComparer.Ordinal)
        .Select(unit => new XElement("Reference", new XAttribute("Include", unit), new XAttribute(GlueUnitMetadata, "true"),
            new XElement("HintPath", $"$(UnrealSharpUserAssemblyDirectory)/{unit}.dll"), new XElement("Private", "false"))));

    private static void GenerateProject(string projectPath, ModuleInfo[] modules)
    {
        GlueTarget target = GeneratorStatics.Target;
        bool isUnit = target.IsUnitProject(projectPath);
        string directory = Path.GetDirectoryName(projectPath)!;
        ModuleInfo[] dependencies = GetDependencies(modules, projectPath).ToArray();
        XElement properties = new("PropertyGroup",
            new XElement("TargetFramework", target.Framework), new XElement("ImplicitUsings", "enable"),
            new XElement("Nullable", "enable"), new XElement("EnableDefaultCompileItems", "false"),
            new XElement("SkipIncludeAnalyzers", "true"), new XElement("UnrealSharpGeneratedProject", "true"),
            new XElement("UnrealSharpTargetProps", target.PropsPath));
        if (modules.All(module => module.Module.IsEditorOnly())) properties.Add(new XElement("IsEditorOnly", "true"));
        XElement compile = new("ItemGroup");
        HashSet<string> folders = new(StringComparer.OrdinalIgnoreCase);
        foreach (ModuleInfo module in modules)
        {
            foreach ((string folder, string pattern) in GetSourceFolders(module))
            {
                string include = Path.Combine(Path.GetRelativePath(directory, folder), pattern).Replace('\\', '/');
                if (folders.Add(include)) compile.Add(new XElement("Compile", new XAttribute("Include", include), new XAttribute("Exclude", "**/obj/**;**/bin/**")));
            }
        }

        // Units reference units as projects so packaging builds them in order; project glue
        // references units as assemblies (see UpdateModuleDependencies).
        XElement references = new("ItemGroup", dependencies.Where(dependency => isUnit || !dependency.IsEngineGlueUnit)
            .Select(dependency => dependency.CsProjPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new XElement("ProjectReference", new XAttribute("Include", Path.GetRelativePath(directory, path)))));
        XElement project = new("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), properties,
            new XElement("Import", new XAttribute("Project", Path.GetRelativePath(directory, Path.Combine(target.PluginDirectory, "UnrealSharp.Shared.props")))), compile, references);
        string[] unitReferences = isUnit ? Array.Empty<string>() : dependencies.Where(dependency => dependency.IsEngineGlueUnit)
            .Select(dependency => dependency.AssemblyName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (unitReferences.Length > 0) project.Add(UnitReferences(unitReferences));
        if (isUnit)
            project.Add(new XElement("ItemGroup", new XElement("Analyzer",
                new XAttribute("Include", "$(UnrealSharpAnalyzersDirectory)/UnrealSharp.ExtensionSourceGenerators.dll"))));
        GlueTarget.WriteIfChanged(projectPath, project.ToString());
    }

    /// <summary>Every source folder and file pattern compiled for a module, including its extensions.</summary>
    internal static IEnumerable<(string Folder, string Pattern)> GetSourceFolders(ModuleInfo module)
    {
        yield return (module.GlueOutputDirectory, "*.generated.cs");
        yield return (module.ExtensionsDirectory, "**/*.cs");
        foreach (ModuleInfo extension in module.Extensions)
        {
            yield return (extension.GlueOutputDirectory, "*.generated.cs");
            yield return (extension.ExtensionsDirectory, "**/*.cs");
            foreach (string folder in extension.Module.GetAdditionalExtensionFolders())
                yield return (Path.Combine(extension.ScriptPath, folder), "**/*.cs");
        }
    }

    internal static void ValidateProjectGraph(IEnumerable<ModuleInfo> modules)
    {
        Dictionary<string, HashSet<string>> graph = new(StringComparer.OrdinalIgnoreCase);
        foreach (ModuleInfo module in modules.Where(module => !module.IsPartOfEngine && !module.IsExtendingModule))
        {
            if (!graph.TryGetValue(module.CsProjPath, out HashSet<string>? dependencies)) graph[module.CsProjPath] = dependencies = new(StringComparer.OrdinalIgnoreCase);
            foreach (ModuleInfo dependency in module.Extensions.Prepend(module).SelectMany(member => member.Dependencies))
                if (!dependency.IsPartOfEngine && !dependency.IsExtendingModule && dependency.CsProjPath != module.CsProjPath) dependencies.Add(dependency.CsProjPath);
        }
        HashSet<string> complete = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> active = new(StringComparer.OrdinalIgnoreCase);
        void Visit(string project)
        {
            if (complete.Contains(project)) return;
            if (!active.Add(project)) throw new InvalidOperationException($"UnrealSharp glue projects form a reference cycle at '{project}'. Remove the cross-module dependency between these project modules.");
            if (graph.TryGetValue(project, out HashSet<string>? dependencies)) foreach (string dependency in dependencies) Visit(dependency);
            active.Remove(project);
            complete.Add(project);
        }
        foreach (string project in graph.Keys) Visit(project);
    }
}

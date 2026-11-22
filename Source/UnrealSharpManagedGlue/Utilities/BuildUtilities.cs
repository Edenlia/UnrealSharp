using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Xml.Linq;
using UnrealBuildTool;
using UnrealSharp.Automation.Utilities;
using UnrealSharp.Shared;

namespace UnrealSharpManagedGlue.Utilities;

public static class BuildUtilities
{
    public static IEnumerable<string> GetFrameworkInputFiles()
    {
        return GetFrameworkInputDirectories().SelectMany(Directory.EnumerateFiles).Where(IsFrameworkInput)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.Ordinal);
    }

    public static IEnumerable<string> GetFrameworkInputDirectories()
    {
        string plugin = GeneratorStatics.Target.PluginDirectory;
        string managed = Path.Combine(plugin, "Managed");
        return EnumerateFrameworkInputDirectories(Path.Combine(managed, "UnrealSharp"))
            .Concat(EnumerateFrameworkInputDirectories(Path.Combine(managed, "Shared")))
            .Concat(new[] { plugin, managed })
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.Ordinal);
    }

    private static IEnumerable<string> EnumerateFrameworkInputDirectories(string directory)
    {
        if (!Directory.Exists(directory)) yield break;
        yield return directory;
        foreach (string child in Directory.EnumerateDirectories(directory))
        {
            string name = Path.GetFileName(child);
            // Build outputs and tests must not invalidate framework inputs or their directory membership.
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(".", StringComparison.Ordinal)
                || name.Contains(".Tests", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string inputDirectory in EnumerateFrameworkInputDirectories(child))
                yield return inputDirectory;
        }
    }

    private static bool IsFrameworkInput(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".csproj" or ".props" or ".targets"
            or ".resx" or ".json" or ".config" or ".md"
        || Path.GetFileName(path).Equals(".editorconfig", StringComparison.OrdinalIgnoreCase);

    public static void PrepareBindings()
    {
        GlueTarget target = GeneratorStatics.Target;
        ModuleInfo[] modules = ModuleUtilities.PackageToModuleInfo.Values.OrderBy(module => module.ModuleName, StringComparer.Ordinal).ToArray();
        target.Projects.Clear();
        target.ModuleAssemblies.Clear();
        target.NativeModules = GeneratorStatics.PluginPolicy.NativeModuleNames.Concat(modules.Select(module => module.ModuleName))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.Ordinal).ToList();
        foreach (ModuleInfo module in modules.Where(module => !module.IsExtendingModule))
            target.ModuleAssemblies.Add(module.ModuleName, module.AssemblyName);
        // Units first, in dependency order, then project glue: consumers that compile the
        // projects one by one (packaging) can follow this order.
        target.Projects.AddRange(GlueUnit.All.Select(unit => unit.CsProjPath));
        target.Projects.AddRange(modules.Where(module => !module.IsPartOfEngine && !module.IsExtendingModule && !module.IsEngineGlueUnit)
            .Select(module => module.CsProjPath).Distinct(StringComparer.OrdinalIgnoreCase));
        ModuleFactory.ValidateProjectGraph(modules);

        // The framework's compile items are prepared independently of optional glue.
        XElement engineItems = new("ItemGroup");
        foreach (ModuleInfo module in modules.Where(module => module.IsPartOfEngine))
            engineItems.Add(new XElement("Compile", new XAttribute("Include", "$(MSBuildThisFileDirectory)" +
                Path.GetRelativePath(target.EngineGlue, module.GlueOutputDirectory).Replace('\\', '/') + "/*.generated.cs")));
        GlueTarget.WriteIfChanged(Path.Combine(target.EngineGlue, "UnrealSharp.EngineGlue.props"), new XElement("Project", engineItems).ToString());
        GlueTargetUtilities.WriteBuildProps(target);
        target.Save();
        int engineSource = modules.Count(module => module.IsEngineGlueUnit && module.IsEngineSource);
        ConsoleUtilities.Log($"Glue layout: {modules.Count(module => module.IsFixedGlue)} framework modules in UnrealSharp.dll, " +
            $"{modules.Count(module => module.IsEngineGlueUnit)} optional engine modules in {GlueUnit.All.Count} units " +
            $"({engineSource} from Engine/Source), {target.Projects.Count - GlueUnit.All.Count} project glue assemblies.");
    }

    public static void BuildUnrealSharpBindings()
    {
        if (!ShouldCompileBindings) return;
        GlueTarget target = GeneratorStatics.Target;
        string[]? extraArguments = target.Type == "Editor" ? ["-p:UnrealSharpBuildBindings=true"] : null;
        BuildIfNeeded("Framework", FileExporter.HasModifiedEngineGlue,
            new[] { Path.Combine(target.BindingsDirectory, "UnrealSharp.dll") },
            () => GetBuildInputs(Array.Empty<string>(), framework: true),
            () => GlueBuildUtilities.BuildFramework(target, extraArguments: extraArguments));
    }

    public static void BuildEngineGlueUnits()
    {
        if (!ShouldCompileBindings) return;
        GlueTarget target = GeneratorStatics.Target;
        // A distributable plugin bundle is built from source; local targets share the unit cache.
        if (target.IsDistributionBuild) GlueBuildUtilities.BuildUnitBindings(target);
        else GlueUnitCache.Build(target);
    }

    public static void BuildProjectBindings()
    {
        if (!ShouldCompileBindings) return;
        GlueTarget target = GeneratorStatics.Target;
        string[] projects = target.Projects.Where(project => !target.IsUnitProject(project)).ToArray();
        BuildGlueIfNeeded("Project", projects, () => GlueBuildUtilities.BuildProjectBindings(target));
        ModuleFactory.SaveModuleDependencies();
    }

    private static void BuildGlueIfNeeded(string stage, string[] projects, Action build)
    {
        if (projects.Length == 0) return;
        HashSet<string> assemblies = projects.Select(project => Path.GetFileNameWithoutExtension(project)!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool dirty = ModuleUtilities.PackageToModuleInfo.Values.Any(module => module.IsDirty && assemblies.Contains(module.AssemblyName));
        string[] outputs = assemblies.Select(assembly => Path.Combine(GeneratorStatics.Target.OutputDirectory, assembly + ".dll")).ToArray();
        BuildIfNeeded(stage, dirty, outputs, () => GetBuildInputs(projects), build);
    }

    private static void BuildIfNeeded(string stage, bool dirty, string[] outputs, Func<string> getInputs, Action build)
    {
        string stamp = Path.Combine(GeneratorStatics.Target.Root, stage + ".Bindings.inputs");
        string inputs = getInputs();
        if (!dirty && outputs.All(File.Exists) && File.Exists(stamp) && File.ReadAllText(stamp) == inputs)
        {
            ConsoleUtilities.Log($"{stage} bindings are unchanged. Skipping managed build.");
            return;
        }

        // A failed build must be retried even when UHT has already saved its generated sources.
        File.Delete(stamp);
        build();
        GlueTarget.WriteIfChanged(stamp, getInputs());
    }

    private static string GetBuildInputs(string[] projects, bool framework = false)
    {
        GlueTarget target = GeneratorStatics.Target;
        List<string> files = new()
        {
            target.PropsPath, Path.Combine(target.EngineGlue, "UE5Rules.Defines.props"),
            Path.Combine(target.PluginDirectory, "UnrealSharp.Build.props"),
            Path.Combine(target.PluginDirectory, "UnrealSharp.AOT.props")
        };
        List<string> references = new();
        if (!framework)
        {
            files.AddRange(projects);
            files.Add(Path.Combine(target.PluginDirectory, "UnrealSharp.Shared.props"));
            files.Add(Path.Combine(target.Root, "UnrealSharp.References.targets"));
            // The unit manifest records the content hash of every materialized engine glue unit.
            files.Add(GlueUnitCache.ManifestPath(target));
            if (Directory.Exists(target.BindingsDirectory))
                references.AddRange(Directory.EnumerateFiles(target.BindingsDirectory, "*.dll"));
        }

        // Another project can rebuild the shared DLL without changing its bytes.
        // Compare reference contents so that rewrite does not invalidate local glue.
        // Fixed module membership changes continue to require a full rebuild.
        return new XElement("Inputs",
            files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => new XElement("File", new XAttribute("Path", path),
                    new XAttribute("Exists", File.Exists(path)), File.Exists(path) ? File.ReadAllText(path) : string.Empty)),
            // Hand-written framework and generator changes do not necessarily change UHT glue.
            // Hash their contents instead of embedding all managed source in the stamp.
            framework ? GetFrameworkInputFiles().Select(path =>
            {
                using FileStream stream = File.OpenRead(path);
                return new XElement("FrameworkInput", new XAttribute("Path", path),
                    new XAttribute("SHA256", Convert.ToHexString(SHA256.HashData(stream))));
            }) : null,
            references.OrderBy(path => path, StringComparer.Ordinal).Select(path =>
            {
                FileInfo file = new(path);
                string hash = string.Empty;
                if (file.Exists)
                {
                    using FileStream stream = file.OpenRead();
                    hash = Convert.ToHexString(SHA256.HashData(stream));
                }
                return new XElement("Reference", new XAttribute("Path", path), new XAttribute("Exists", file.Exists),
                    new XAttribute("SHA256", hash));
            })).ToString();
    }

    public static void PublishRuntimeContext()
    {
        if (!ShouldCompileBindings) return;
        // Publish the complete load list only after both glue build phases succeed.
        GlueBuildUtilities.EmitGlueLoadOrder(GeneratorStatics.Target);
        GlueTargetUtilities.PublishRuntimeContext(GeneratorStatics.Target);
    }

    // Ordinary non-Editor UHT generates source; PackageProject compiles it into
    // the archive. BuildPlugin also compiles its non-Editor distribution bundles.
    private static bool ShouldCompileBindings =>
        GeneratorStatics.Target.IsDistributionBuild || GeneratorStatics.TargetType == TargetType.Editor;

    public static void GenerateUserSolution()
    {
        if (GeneratorStatics.TargetType != TargetType.Editor || GeneratorStatics.Target.Distribution || string.IsNullOrEmpty(GeneratorStatics.Target.ProjectFile)) return;
        List<KeyValuePair<string, string>> arguments = new()
        {
            new("TargetType", GeneratorStatics.TargetType.ToString()), new("TargetConfiguration", GeneratorStatics.TargetConfiguration.ToString()),
            new("TargetPlatform", GeneratorStatics.TargetPlatform.ToString()), new("UnrealSharpTargetManifest", GeneratorStatics.Target.ManifestPath)
        };
        if (!UnrealSharpAutomationUtilities.InvokeUnrealSharpAutomation("GenerateUserSolution", arguments))
            throw new InvalidOperationException("Failed to generate the UnrealSharp user solution.");
    }
}

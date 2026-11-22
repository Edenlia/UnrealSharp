using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using EpicGames.UHT.Tables;
using EpicGames.UHT.Utils;
using Microsoft.Extensions.Logging;
using UnrealBuildTool;
using UnrealSharpManagedGlue;
using UnrealSharpManagedGlue.Utilities;
using UnrealSharpManagedGlue.PropertyTranslators;

[UnrealHeaderTool]
public static class Program
{
    private static readonly object ExporterLock = new();
    private static readonly ConcurrentDictionary<Assembly, (string Path, string Hash)> ResolvedAssemblySources = new();
    private const int ExportStageCount = 5;

    static Program()
    {
        AssemblyLoadContext.Default.Resolving += ResolveAssembly;
    }

    private static Assembly? ResolveAssembly(AssemblyLoadContext context, AssemblyName assemblyName)
    {
        string? baseDirectory = Path.GetDirectoryName(typeof(Program).Assembly.Location);

        if (baseDirectory == null)
        {
            return null;
        }

        string assemblyPath = Path.Combine(baseDirectory, $"{assemblyName.Name}.dll");
        string pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");

        if (File.Exists(pdbPath))
        {
            byte[] assemblyBytes = File.ReadAllBytes(assemblyPath);
            using MemoryStream assemblyFile = new(assemblyBytes, writable: false);
            using FileStream pdbFile = File.Open(pdbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assembly newAssembly = AssemblyLoadContext.Default.LoadFromStream(assemblyFile, pdbFile);
            // Stream-loaded assemblies have an empty Location. Retain the
            // actual source used by this resolver for producer dependencies.
            if (string.IsNullOrEmpty(newAssembly.Location))
            {
                ValidateAssemblyMvid(newAssembly, assemblyBytes, assemblyPath);
                ResolvedAssemblySources.TryAdd(newAssembly, (assemblyPath, Convert.ToHexString(SHA256.HashData(assemblyBytes))));
            }
            return newAssembly;
        }

        return AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
    }

    private static void ValidateAssemblyMvid(Assembly assembly, byte[] bytes, string path)
    {
        using PEReader image = new(new MemoryStream(bytes, writable: false));
        MetadataReader metadata = image.GetMetadataReader();
        Guid sourceMvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        if (assembly.ManifestModule.ModuleVersionId != sourceMvid)
            throw new InvalidDataException($"Loaded producer assembly does not match source '{path}'. Retry with a new UHT process.");
    }

    internal static (string Path, string? LoadedHash) GetAssemblySource(Assembly assembly)
    {
        if (!string.IsNullOrEmpty(assembly.Location))
            return (Path.GetFullPath(assembly.Location), null);
        if (ResolvedAssemblySources.TryGetValue(assembly, out var source))
            return (Path.GetFullPath(source.Path), source.Hash);
        throw new InvalidOperationException($"Cannot identify the source file of loaded producer assembly '{assembly.FullName}'.");
    }
    
    [UhtExporter(Name = "UnrealSharpCore", Description = "Exports C++ to C# code", Options = UhtExporterOptions.Default, ModuleName = "UnrealSharpCore")]
    private static void Main(IUhtExportFactory factory)
    {
        // UBT can run multiple UHT sessions concurrently in the same process for different target groups.
        // Serialize exporter runs to protect shared static state and output files.
        lock (ExporterLock)
        {
            GenerateBindings(factory);
        }
    }

    private static void GenerateBindings(IUhtExportFactory factory)
    {
        ConsoleUtilities.Log($"Initializing UnrealSharp C# bindings generator for {factory.Session.Manifest?.TargetName}...");
        
        try
        {
            ResetRunState();
            GeneratorStatics.Initialize(factory);
            // Source targets share the active glue context per target type. A build
            // for another platform can replace it without changing native headers.
            // Track the context so returning to a cached target regenerates its glue.
            factory.AddExternalDependency(GeneratorStatics.Target.ManifestPath);
            // Disabling a plugin removes modules without touching any header, which alone would not
            // rerun UHT, leaving the plugin's glue compiled and loadable. The plugin selection lives
            // in the project descriptor and the target rules, so they are export inputs too.
            AddProjectSelectionDependencies(factory);
            // Files track edits/removals; directories also invalidate UHT for newly added framework inputs.
            foreach (string input in BuildUtilities.GetFrameworkInputDirectories().Concat(BuildUtilities.GetFrameworkInputFiles()))
                factory.AddExternalDependency(input);
            PropertyTranslatorManager.Initialize();
            ModuleFactory.Initialize();
            RunStage(1, "Export C# bindings", () => ExportBindings((completed, total) =>
            {
                ReportProgress($"Export C# bindings ({completed}/{total} modules)", (double)completed / total);
            }));
            RunStage(2, "Clean up obsolete bindings", FileExporter.CleanOldExportedFiles);
            RunStage(3, "Build UnrealSharp managed assemblies", () =>
            {
                BuildUtilities.PrepareBindings();
                BuildUtilities.BuildUnrealSharpBindings();
            });
            RunStage(4, "Synchronize and build project glue", () =>
            {
                ModuleFactory.SyncModuleProjects();
                BuildUtilities.BuildEngineGlueUnits();
                BuildUtilities.BuildProjectBindings();
                BuildUtilities.PublishRuntimeContext();
            });
            RunStage(5, "Prepare C# solution", BuildUtilities.GenerateUserSolution);
            TaskManager.WaitForTasks();
            if (factory.Session.HasErrors)
            {
                throw new InvalidOperationException("UnrealSharp export did not complete successfully.");
            }
            ExporterValidator.CompleteExport();
            if (ExporterProducerContext.IsTracking) ExporterProducerContext.Complete();
            ReportProgress("C# setup complete", ExportStageCount);

            void RunStage(int stage, string message, Action action)
            {
                ConsoleUtilities.Log($"[{stage}/{ExportStageCount}] {message}...");
                ReportProgress($"[{stage}/{ExportStageCount}] {message}", stage - 1);
                Stopwatch stopwatch = Stopwatch.StartNew();
                action();
                ConsoleUtilities.Log($"[{stage}/{ExportStageCount}] {message} finished in {stopwatch.Elapsed.TotalSeconds:F2}s.");
            }

            void ReportProgress(string message, double completedStages)
            {
                if (ProgressWriter.bWriteMarkup)
                {
                    int percent = (int)Math.Round(completedStages * 100 / ExportStageCount);
                    factory.Session.Logger.LogInformation("@progress 'UnrealSharp: {Message}' {Percent}%", message, percent);
                }
            }
        }
        catch
        {
            ExporterProducerContext.InvalidateCompletion();
            throw;
        }
        finally
        {
            try
            {
                // Failed exports can still have workers using the current run's state.
                TaskManager.WaitForTasks();
            }
            finally
            {
                ResetRunState();
            }
        }
    }

    private static void ResetRunState()
    {
        FileExporter.Reset();
        PackageHeadersTracker.Reset();
        ModuleUtilities.Reset();
        PropertyTranslatorManager.Reset();
        InclusionLists.Reset();
        ModuleFactory.Reset();
        ExporterValidator.Reset();
        UnrealSharpSettingsUtilities.Reset();
        UnrealSharp.Automation.Utilities.UnrealSharpSettingsUtilities.Reset();
        GeneratorStatics.Reset();
        ExporterProducerContext.Reset();
    }

    private static void AddProjectSelectionDependencies(IUhtExportFactory factory)
    {
        string? projectFile = factory.Session.ProjectFile;
        if (string.IsNullOrEmpty(projectFile)) return;
        factory.AddExternalDependency(projectFile);
        string source = Path.Combine(Path.GetDirectoryName(projectFile)!, "Source");
        if (!Directory.Exists(source)) return;
        foreach (string targetRules in Directory.EnumerateFiles(source, "*.Target.cs", SearchOption.TopDirectoryOnly))
            factory.AddExternalDependency(targetRules);
    }

    private static void ExportBindings(Action<int, int> reportProgress)
    {
        try
        {
            GlueGenerator.GenerateBindings(reportProgress);
        }
        catch (Exception ex)
        {
            ConsoleUtilities.Log("Critical failure during export process:");
            ConsoleUtilities.Log(ex.ToString());
            GeneratorStatics.Factory.Session.LogError("UnrealSharp C# bindings export failed.");
            throw;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UnrealBuildTool;
using UnrealSharp.Automation.BuildCommands;
using UnrealSharp.Automation.Utilities;
using UnrealSharp.Shared;

namespace UnrealSharpManagedGlue.Utilities;

/// <summary>
/// Content-addressed cache of compiled engine glue units.
///
/// Every unit gets a Merkle hash over all of its compile inputs: the generated sources, the
/// framework and analyzer assemblies it compiles against, the build props, the SDK and the hashes
/// of the units it references. A cache entry (GlueCache/&lt;Unit&gt;/&lt;Hash&gt;) is immutable and is
/// published atomically, so projects sharing this plugin reuse identical units and never overwrite
/// assemblies another project uses. Each project only materializes the units of its own target
/// into its Binaries/Managed directory and loads exactly those.
/// </summary>
public static class GlueUnitCache
{
    // Bump when the hash inputs or the entry layout change.
    private const int FormatVersion = 1;
    private const string EntryFileName = "entry.json";
    private const string IdSuffix = ".glue-id";
    private static readonly string[] OutputSuffixes = [".dll", ".pdb", ".xml"];
    private static readonly string[] FrameworkAssemblies = ["UnrealSharp", "UnrealSharp.Core", "UnrealSharp.Binds", "UnrealSharp.Log", "UnrealSharp.Plugins"];

    public static string ManifestPath(GlueTarget target) => Path.Combine(target.Root, "UnrealSharp.GlueUnits.json");

    public static void Build(GlueTarget target)
    {
        Stopwatch timer = Stopwatch.StartNew();
        IReadOnlyList<GlueUnit> units = GlueUnit.All;
        FileHashes hashes = FileHashes.Load(Path.Combine(target.Root, "UnrealSharp.GlueFileHashes.json"));
        string baseHash = ComputeBaseHash(target, hashes);
        foreach (GlueUnit unit in units) unit.Hash = ComputeUnitHash(unit, baseHash, hashes);
        hashes.Save();
        TimeSpan hashTime = timer.Elapsed;

        string configuration = Enum.Parse<UnrealTargetConfiguration>(target.Configuration).GetDotNetBuildConfiguration();
        HashSet<GlueUnit> misses = units.Where(unit => !IsComplete(EntryDirectory(target, unit))).ToHashSet();
        if (misses.Count > 0)
        {
            // A missing unit compiles against its references' bin outputs (BuildProjectReferences=false).
            foreach (GlueUnit dependency in Closure(misses).Where(unit => !misses.Contains(unit)))
                Materialize(EntryDirectory(target, dependency), BinDirectory(target, dependency, configuration), dependency, useIdFile: true);
            BuildMisses(target, units, misses, configuration);
        }
        TimeSpan buildTime = timer.Elapsed - hashTime;

        Dictionary<string, string> previous = ReadManifest(target);
        int copied = 0;
        foreach (GlueUnit unit in units)
        {
            if (previous.TryGetValue(unit.Name, out string? hash) && hash == unit.Hash && File.Exists(Path.Combine(target.OutputDirectory, unit.Name + ".dll")))
                continue;
            Materialize(EntryDirectory(target, unit), target.OutputDirectory, unit, useIdFile: false);
            copied++;
        }
        RemoveStaleOutputs(target, previous.Keys.Where(name => units.All(unit => !string.Equals(unit.Name, name, StringComparison.OrdinalIgnoreCase))));
        GlueTarget.WriteIfChanged(ManifestPath(target), JsonSerializer.Serialize(units.ToDictionary(unit => unit.Name, unit => unit.Hash),
            new JsonSerializerOptions { WriteIndented = true }));

        ConsoleUtilities.Log($"Engine glue units: {units.Count} total, {units.Count - misses.Count} reused from cache, {misses.Count} compiled, " +
            $"{copied} materialized (hash {hashTime.TotalSeconds:F2}s, compile {buildTime.TotalSeconds:F2}s, total {timer.Elapsed.TotalSeconds:F2}s).");
    }

    private static void BuildMisses(GlueTarget target, IReadOnlyList<GlueUnit> units, HashSet<GlueUnit> misses, string configuration)
    {
        // Compile only the missing units, level by level: each wave references the previous
        // waves and the cached units as finished outputs instead of building them again.
        Dictionary<GlueUnit, int> levels = new();
        foreach (GlueUnit unit in units)
            levels[unit] = unit.Dependencies.Count == 0 ? 0 : unit.Dependencies.Max(dependency => levels[dependency]) + 1;
        UnrealTargetConfiguration buildConfiguration = Enum.Parse<UnrealTargetConfiguration>(target.Configuration);
        foreach (IGrouping<int, GlueUnit> wave in misses.GroupBy(unit => levels[unit]).OrderBy(group => group.Key))
        {
            string directory = Path.Combine(target.Root, "Build", GlueTarget.UnitsDirectoryName, "Wave" + wave.Key);
            Directory.CreateDirectory(directory);
            foreach (string stale in Directory.EnumerateFiles(directory).Where(path => Path.GetExtension(path) is ".sln" or ".slnx"))
                File.Delete(stale);
            WriteSlnx(Path.Combine(directory, "Units.slnx"), directory, wave.Select(unit => unit.CsProjPath));
            ConsoleUtilities.Log($"Compiling engine glue units (wave {wave.Key}): {string.Join(", ", wave.Select(unit => unit.Name))}");
            List<string> arguments = GlueTargetUtilities.BuildArguments(target);
            arguments.AddRange([
                "--no-incremental", "-p:BuildProjectReferences=false", "-p:RestoreRecursive=false",
                "-p:ShouldUnsetParentConfigurationAndPlatform=false", $"-p:UnrealSharpUserAssemblyDirectory={target.OutputDirectory}"]);
            BuildSolution.RunBuild(directory, buildConfiguration, publish: false, arguments);
            foreach (GlueUnit unit in wave) Store(target, unit, BinDirectory(target, unit, configuration));
        }
    }

    private static void WriteSlnx(string path, string directory, IEnumerable<string> projects)
    {
        StringBuilder text = new("<Solution>\n");
        foreach (string project in projects.OrderBy(project => project, StringComparer.Ordinal))
            text.Append("  <Project Path=\"").Append(Path.GetRelativePath(directory, project).Replace('\\', '/')).Append("\" />\n");
        GlueTarget.WriteIfChanged(path, text.Append("</Solution>\n").ToString());
    }

    private static void Store(GlueTarget target, GlueUnit unit, string binDirectory)
    {
        string entry = EntryDirectory(target, unit);
        if (!File.Exists(Path.Combine(binDirectory, unit.Name + ".dll")))
            throw new InvalidOperationException($"Engine glue unit '{unit.Name}' did not produce {Path.Combine(binDirectory, unit.Name + ".dll")}.");
        File.WriteAllText(Path.Combine(binDirectory, unit.Name + IdSuffix), unit.Hash);
        if (IsComplete(entry)) return;

        // Publish atomically: a reader sees either no entry or a complete one.
        string staging = entry + ".tmp-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        foreach (string suffix in OutputSuffixes)
        {
            string source = Path.Combine(binDirectory, unit.Name + suffix);
            if (File.Exists(source)) File.Copy(source, Path.Combine(staging, unit.Name + suffix));
        }
        File.WriteAllText(Path.Combine(staging, EntryFileName), JsonSerializer.Serialize(new
        {
            unit.Name, unit.Hash, Modules = unit.Modules.Select(module => module.ModuleName),
            Dependencies = unit.Dependencies.Select(dependency => dependency.Name + "/" + dependency.Hash),
            Producer = target.ProjectFile, CreatedUtc = DateTime.UtcNow,
        }, new JsonSerializerOptions { WriteIndented = true }));
        try
        {
            Directory.Move(staging, entry);
        }
        catch (IOException) when (IsComplete(entry))
        {
            // Another project published the identical entry first.
            Directory.Delete(staging, recursive: true);
        }
    }

    private static void Materialize(string entry, string destination, GlueUnit unit, bool useIdFile)
    {
        if (!IsComplete(entry)) throw new InvalidOperationException($"Engine glue unit '{unit.Name}' ({unit.Hash}) is missing from the cache.");
        string idFile = Path.Combine(destination, unit.Name + IdSuffix);
        if (useIdFile && File.Exists(idFile) && File.ReadAllText(idFile) == unit.Hash && File.Exists(Path.Combine(destination, unit.Name + ".dll")))
            return;
        Directory.CreateDirectory(destination);
        foreach (string suffix in OutputSuffixes)
        {
            string source = Path.Combine(entry, unit.Name + suffix);
            string target = Path.Combine(destination, unit.Name + suffix);
            if (File.Exists(source)) File.Copy(source, target, overwrite: true);
            else if (File.Exists(target)) File.Delete(target);
        }
        if (useIdFile) File.WriteAllText(idFile, unit.Hash);
    }

    private static void RemoveStaleOutputs(GlueTarget target, IEnumerable<string> removedUnits)
    {
        // A unit of a disabled plugin must not stay loadable or referenceable by this project.
        foreach (string name in removedUnits.Append("_MergedEnginePlugin"))
            foreach (string suffix in OutputSuffixes.Append(".deps.json"))
            {
                string path = Path.Combine(target.OutputDirectory, name + suffix);
                if (File.Exists(path)) File.Delete(path);
            }
    }

    private static Dictionary<string, string> ReadManifest(GlueTarget target)
    {
        string path = ManifestPath(target);
        if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return new Dictionary<string, string>(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new(),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static IEnumerable<GlueUnit> Closure(IEnumerable<GlueUnit> roots)
    {
        HashSet<GlueUnit> visited = new();
        Stack<GlueUnit> pending = new(roots);
        while (pending.TryPop(out GlueUnit? unit))
        {
            if (!visited.Add(unit)) continue;
            foreach (GlueUnit dependency in unit.Dependencies) pending.Push(dependency);
        }
        return visited;
    }

    private static bool IsComplete(string entry) => File.Exists(Path.Combine(entry, EntryFileName));

    private static string EntryDirectory(GlueTarget target, GlueUnit unit) =>
        Path.Combine(target.GlueCacheDirectory, unit.Name, unit.Hash.Substring(0, 24));

    private static string BinDirectory(GlueTarget target, GlueUnit unit, string configuration) =>
        Path.Combine(unit.Directory, "bin", configuration, target.Framework);

    private static string ComputeBaseHash(GlueTarget target, FileHashes hashes)
    {
        StringBuilder inputs = new();
        inputs.AppendLine($"format={FormatVersion}");
        inputs.AppendLine($"target={target.Type}|{target.Configuration}|{target.Platform}|{target.Architecture}|{target.Framework}");
        inputs.AppendLine($"sdk={DotNetUtilities.DotNetExecutable}|{DotNetUtilities.LatestDotNetSdkVersionInfo.VersionName}");
        foreach (string assembly in FrameworkAssemblies)
            inputs.AppendLine($"framework={assembly}|{hashes.Get(Path.Combine(target.BindingsDirectory, assembly + ".dll"))}");
        string analyzers = Path.Combine(target.BindingsRoot, "netstandard2.0");
        if (Directory.Exists(analyzers))
            foreach (string analyzer in Directory.EnumerateFiles(analyzers, "*.dll").OrderBy(path => path, StringComparer.Ordinal))
                inputs.AppendLine($"analyzer={Path.GetFileName(analyzer)}|{hashes.Get(analyzer)}");
        foreach (string props in new[] { "UnrealSharp.Shared.props", "UnrealSharp.Build.props", "UnrealSharp.AOT.props" })
            inputs.AppendLine($"props={props}|{hashes.Get(Path.Combine(target.PluginDirectory, props))}");
        inputs.AppendLine($"defines={hashes.Get(Path.Combine(target.EngineGlue, "UE5Rules.Defines.props"))}");
        return Hash(inputs.ToString());
    }

    private static string ComputeUnitHash(GlueUnit unit, string baseHash, FileHashes hashes)
    {
        // Only content and relative names: the same unit hashes identically in every project.
        StringBuilder inputs = new();
        inputs.AppendLine(baseHash).AppendLine("unit=" + unit.Name);
        foreach (ModuleInfo module in unit.Modules)
        {
            inputs.AppendLine($"module={module.ModuleName}|editorOnly={module.Module.IsEditorOnly()}");
            int folderIndex = 0;
            foreach ((string folder, string pattern) in ModuleFactory.GetSourceFolders(module))
            {
                folderIndex++;
                if (!Directory.Exists(folder)) continue;
                SearchOption option = pattern.StartsWith("**", StringComparison.Ordinal) ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (string file in Directory.EnumerateFiles(folder, Path.GetFileName(pattern), option)
                             .Where(path => !IsBuildOutput(folder, path))
                             .OrderBy(path => path, StringComparer.Ordinal))
                    inputs.AppendLine($"{folderIndex}:{Path.GetRelativePath(folder, file).Replace('\\', '/')}|{hashes.Get(file)}");
            }
        }
        foreach (GlueUnit dependency in unit.Dependencies.OrderBy(dependency => dependency.Name, StringComparer.Ordinal))
            inputs.AppendLine($"dependency={dependency.Name}|{dependency.Hash}");
        return Hash(inputs.ToString());
    }

    private static bool IsBuildOutput(string folder, string path)
    {
        string relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
        return relative.StartsWith("obj/", StringComparison.Ordinal) || relative.StartsWith("bin/", StringComparison.Ordinal) ||
            relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal);
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>File content hashes keyed by size and modification time, so unchanged files are not reread.</summary>
    private sealed class FileHashes
    {
        private readonly string _path;
        private readonly Dictionary<string, Entry> _entries;
        private readonly Dictionary<string, Entry> _used = new(StringComparer.Ordinal);
        private bool _changed;

        private sealed record Entry(long Length, long Ticks, string Hash);

        private FileHashes(string path, Dictionary<string, Entry> entries)
        {
            _path = path;
            _entries = entries;
        }

        public static FileHashes Load(string path)
        {
            Dictionary<string, Entry>? entries = null;
            try
            {
                if (File.Exists(path)) entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path));
            }
            catch (JsonException)
            {
                entries = null;
            }
            return new FileHashes(path, entries ?? new Dictionary<string, Entry>(StringComparer.Ordinal));
        }

        public string Get(string path)
        {
            FileInfo file = new(path);
            if (!file.Exists) return "missing";
            long ticks = file.LastWriteTimeUtc.Ticks;
            if (!_entries.TryGetValue(path, out Entry? entry) || entry.Length != file.Length || entry.Ticks != ticks)
            {
                using FileStream stream = file.OpenRead();
                entry = new Entry(file.Length, ticks, Convert.ToHexString(SHA256.HashData(stream)));
                _entries[path] = entry;
                _changed = true;
            }
            _used[path] = entry;
            return entry.Hash;
        }

        public void Save()
        {
            // Keep only files of this export so that the record does not grow without bound.
            if (!_changed && _used.Count == _entries.Count) return;
            GlueTarget.WriteIfChanged(_path, JsonSerializer.Serialize(_used));
        }
    }
}

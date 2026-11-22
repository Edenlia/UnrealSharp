using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using EpicGames.UHT.Types;
using UnrealSharpManagedGlue.PropertyTranslators;
using UnrealSharpManagedGlue.SourceGeneration;
using UnrealSharp.Shared;

namespace UnrealSharpManagedGlue.Utilities;

public static class FileExporter
{
	private static readonly object[] FileLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
	private static readonly ConcurrentDictionary<string, byte> AffectedFiles = new(StringComparer.OrdinalIgnoreCase);

	public static bool HasModifiedEngineGlue { get; private set; }
	internal static string[] GetAffectedFiles() => AffectedFiles.Keys.ToArray();

	public static void Reset()
	{
		AffectedFiles.Clear();
		HasModifiedEngineGlue = false;
	}

	public static void SaveGlueToDisk(UhtType type, GeneratorStringBuilder stringBuilder)
	{
		string directory = type.Package.GetModuleInfo().GlueOutputDirectory;
		SaveGlueToDisk(type.Package, directory, type.EngineName, stringBuilder.ToString());
	}

	public static string GetFilePath(string typeName, string directory)
	{
		return Path.GetFullPath(Path.Combine(directory, $"{typeName}.generated.cs"));
	}

	public static void SaveGlueToDisk(UhtPackage package, string directory, string typeName, string text)
	{
		string absoluteFilePath = GetFilePath(typeName, directory);
		// Keep both the comparison and write serialized for the same output path.
		uint lockIndex = unchecked((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(absoluteFilePath)) % (uint)FileLocks.Length;
		lock (FileLocks[lockIndex])
		{
			ExporterProducerContext.EnsureSafePath(absoluteFilePath);
			AffectedFiles.TryAdd(absoluteFilePath, 0);
			FileInfo fileInfo = new(absoluteFilePath);
			// File.WriteAllText writes generated files as UTF-8 without a BOM.
			if (fileInfo.Exists && fileInfo.Length == Encoding.UTF8.GetByteCount(text) && File.ReadAllText(absoluteFilePath) == text)
			{
				return;
			}

			ExporterProducerContext.InvalidateCompletion();
			if (!Directory.Exists(directory))
			{
				ExporterProducerContext.EnsureSafePath(absoluteFilePath);
				Directory.CreateDirectory(directory);
			}

			ExporterProducerContext.EnsureSafePath(absoluteFilePath);
			File.WriteAllText(absoluteFilePath, text);
			package.GetModuleInfo().MarkDirty();

			if (package.GetModuleInfo().IsPartOfEngine)
			{
				HasModifiedEngineGlue = true;
			}
		}
	}

	public static void AddUnchangedType(UhtType type)
	{
		string engineName = type is UhtFunction function ? DelegateBasePropertyTranslator.GetDelegateName(function) : type.EngineName;

		string directory = type.Package.GetPackageOutputDirectory();

		AffectedFiles.TryAdd(GetFilePath(engineName, directory), 0);

		if (type is UhtStruct uhtStruct && uhtStruct.Functions.Any(f => f.HasMetadata("ExtensionMethod")))
		{
			AffectedFiles.TryAdd(GetFilePath($"{engineName}_Extensions", directory), 0);
		}
	}

	public static void CleanOldExportedFiles()
	{
		ConsoleUtilities.Log("Cleaning up old generated C# glue files...");

		foreach (ModuleInfo plugin in ModuleUtilities.PackageToModuleInfo.Values)
		{
			CleanOldFilesInDirectories(plugin.GlueOutputDirectory, plugin);
		}

		RemoveDepartedOutputs();
	}

	/// <summary>
	/// Membership changes are exported incrementally, so remove the generated sources of modules
	/// and the projects of units that left this target. Nothing may compile or package them again.
	/// </summary>
	private static void RemoveDepartedOutputs()
	{
		GlueTarget target = GeneratorStatics.Target;
		HashSet<string> current = new(ModuleUtilities.PackageToModuleInfo.Values.Select(module => Path.GetFullPath(module.GlueOutputDirectory)),
			StringComparer.OrdinalIgnoreCase);
		if (Directory.Exists(target.Root))
		{
			foreach (string directory in Directory.EnumerateDirectories(target.Root))
			{
				if (current.Contains(Path.GetFullPath(directory))) continue;
				// A module output directory, including its generated project and build products.
				if (Directory.GetFiles(directory, "*.generated.cs", SearchOption.TopDirectoryOnly).Length == 0) continue;
				ExporterProducerContext.InvalidateCompletion();
				ExporterProducerContext.EnsureSafePath(directory);
				Directory.Delete(directory, recursive: true);
			}
		}

		// The merged engine plugin project of the previous layout.
		foreach (string legacy in new[] { Path.Combine(target.Root, "_MergedEnginePlugin"), Path.Combine(target.Root, "Build", "EnginePlugin") })
		{
			if (!Directory.Exists(legacy)) continue;
			ExporterProducerContext.InvalidateCompletion();
			ExporterProducerContext.EnsureSafePath(legacy);
			Directory.Delete(legacy, recursive: true);
		}

		if (!Directory.Exists(target.UnitsDirectory)) return;
		HashSet<string> units = new(GlueUnit.All.Select(unit => unit.Name), StringComparer.OrdinalIgnoreCase);
		foreach (string directory in Directory.EnumerateDirectories(target.UnitsDirectory))
		{
			if (units.Contains(Path.GetFileName(directory))) continue;
			ExporterProducerContext.InvalidateCompletion();
			ExporterProducerContext.EnsureSafePath(directory);
			Directory.Delete(directory, recursive: true);
		}
	}

	public static void CleanGeneratedFolder(string path)
	{
		if (!Directory.Exists(path))
		{
			return;
		}
    
		DirectoryInfo root = new DirectoryInfo(path);
		foreach (FileSystemInfo item in root.GetFileSystemInfos())
		{
			if (item is DirectoryInfo dir)
			{
				dir.Delete(true);
			}
			else
			{
				item.Delete();
			}
		}
	}

	private static void CleanOldFilesInDirectories(string path, ModuleInfo module)
	{
		ExporterProducerContext.EnsureSafePath(path);
		if (!Directory.Exists(path))
		{
			return;
		}

		if (!PackageHeadersTracker.HasModuleBeenExported(Path.GetFileName(path)))
		{
			return;
		}
        
		foreach (string directory in Directory.GetDirectories(path))
		{
			CleanOldFilesInDirectories(directory, module);
		}
        
		string[] files = Directory.GetFiles(path);
		foreach (string file in files)
		{
			if (!file.EndsWith(".generated.cs", StringComparison.Ordinal) || AffectedFiles.ContainsKey(Path.GetFullPath(file)))
			{
				continue;
			}
            
			try 
			{
				ExporterProducerContext.InvalidateCompletion();
				ExporterProducerContext.EnsureSafePath(file);
				File.Delete(file);
				module.MarkDirty();
				if (module.IsPartOfEngine) HasModifiedEngineGlue = true;
			}
			catch (IOException exception) 
			{
				ConsoleUtilities.Log($"Failed to delete file {file}: {exception.Message}");
			}
		}

		if (!Directory.Exists(path) || Directory.GetFileSystemEntries(path).Length != 0)
		{
			return;
		}
        
		try 
		{
			ExporterProducerContext.EnsureSafePath(path);
			Directory.Delete(path, false);
		}
		catch (IOException exception)
		{
			ConsoleUtilities.Log($"Failed to delete directory {path}: {exception.Message}");
		}
	}
}

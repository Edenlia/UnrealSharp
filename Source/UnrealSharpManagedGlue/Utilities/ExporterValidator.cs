using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Text.Json;

namespace UnrealSharpManagedGlue.Utilities;

/// <summary>
/// Decides which generated sources are still valid. The framework sources are shared by every
/// project of this plugin copy and are only regenerated when they would change (another generator
/// or framework layout). A target's own sources are regenerated when its generator changed; a new
/// target or a changed plugin selection is exported incrementally.
/// </summary>
public static class ExporterValidator
{
	public static void Reset()
	{
		PendingLayout = null;
		PendingSharedLayout = null;
	}

	private static string? PendingLayout;
	private static string? PendingSharedLayout;
	private static string AssemblyModificationTimeFile => Path.Combine(GeneratorStatics.Target.Root, "GlueGeneratorTimestamp");

	static bool HasAssemblyRecentlyChanged()
	{
		string executingAssemblyPath = Assembly.GetExecutingAssembly().Location;
		DateTime executingAssemblyLastWriteTime = File.GetLastWriteTimeUtc(executingAssemblyPath);

		if (!File.Exists(AssemblyModificationTimeFile))
		{
			return true;
		}

		string savedTimestamp = File.ReadAllText(AssemblyModificationTimeFile);
		if (!DateTime.TryParse(savedTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime savedTimestampUtc))
		{
			return true;
		}

		return executingAssemblyLastWriteTime > savedTimestampUtc;
	}

	public static void ValidateExporter()
	{
		PendingLayout = null;
		PendingSharedLayout = null;
		ConsoleUtilities.Log("Validating exporter...");
		string layoutPath = Path.Combine(GeneratorStatics.Target.Root, "GlueLayout.json");
		string sharedLayoutPath = Path.Combine(GeneratorStatics.Target.EngineGlue, "UnrealSharp.GlueLayout.json");
		string layout = JsonSerializer.Serialize(new
		{
			// Exclusions affect both target bindings and the shared engine bindings.
			UnrealSharpSettingsUtilities.ExcludedHeaderPaths,
			GeneratorStatics.Target.IntermediateDirectory,
			// Targets with the same type reuse this directory.
			GeneratorStatics.Target.Name,
			GeneratorStatics.Target.Platform,
			GeneratorStatics.Target.Architecture,
			Modules = ModuleUtilities.PackageToModuleInfo.Values
				.OrderBy(module => module.ModuleName, StringComparer.Ordinal)
				.Select(module => new { module.ModuleName, module.AssemblyName })
		});
		// Framework sources are shared by every project of this plugin copy. They depend on the
		// generator and on the framework module set, never on a project's optional plugins.
		string sharedLayout = JsonSerializer.Serialize(new
		{
			Generator = Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId,
			UnrealSharpSettingsUtilities.ExcludedHeaderPaths,
			GeneratorStatics.Target.Type,
			GeneratorStatics.Target.Configuration,
			GeneratorStatics.Target.Platform,
			GeneratorStatics.Target.Architecture,
			Modules = ModuleUtilities.PackageToModuleInfo.Values
				.Where(module => module.AssemblyName == "UnrealSharp")
				.OrderBy(module => module.ModuleName, StringComparer.Ordinal)
				.Select(module => new
				{
					module.ModuleName,
					module.GlueOutputDirectory,
					Defines = module.Module.GetModule().PublicDefines.OrderBy(define => define, StringComparer.Ordinal)
				})
		});
		bool targetChanged = !File.Exists(layoutPath) || File.ReadAllText(layoutPath) != layout;
		bool sharedChanged = !File.Exists(sharedLayoutPath) || File.ReadAllText(sharedLayoutPath) != sharedLayout;
		bool newTarget = !File.Exists(layoutPath) && !File.Exists(AssemblyModificationTimeFile);
		bool generatorChanged = !newTarget && HasAssemblyRecentlyChanged();

		bool producerMatches = ExporterProducerContext.Initialize();
		if (ExporterProducerContext.IsTracking && (!producerMatches || targetChanged || sharedChanged || generatorChanged))
		{
			// Packaged targets keep the transactional full re-export of the producer protocol.
			ConsoleUtilities.Log("Exporter or assembly membership changed. Re-exporting bindings for this target...");
			ExporterProducerContext.CleanGeneratedOutputs();
			PendingLayout = layout;
			PendingSharedLayout = sharedLayout;
			return;
		}

		if (sharedChanged || generatorChanged)
		{
			ConsoleUtilities.Log(sharedChanged
				? "Framework glue layout or generator changed. Re-exporting shared framework bindings..."
				: "Glue generator changed. Re-exporting bindings for this target...");
			CleanModules(cleanFramework: sharedChanged, cleanTarget: generatorChanged);
			PendingLayout = layout;
			PendingSharedLayout = sharedLayout;
			return;
		}

		if (targetChanged)
		{
			// Every module writes to its own directory and a new module has no header record yet,
			// so the existing output stays valid. Departed modules are removed after the export.
			ConsoleUtilities.Log(newTarget
				? "Exporting bindings for a new target..."
				: "Optional module membership changed. Exporting incrementally...");
			PendingLayout = layout;
			PendingSharedLayout = sharedLayout;
		}
		ExporterProducerContext.PrepareIncrementalExport();
		PackageHeadersTracker.DeserializeModuleHeaders();
	}

	public static void CompleteExport()
	{
		if (PendingLayout == null) return;
		// A failed export must retry rather than mark incomplete output current.
		CreateTimestamp();
		File.WriteAllText(Path.Combine(GeneratorStatics.Target.Root, "GlueLayout.json"), PendingLayout);
		File.WriteAllText(Path.Combine(GeneratorStatics.Target.EngineGlue, "UnrealSharp.GlueLayout.json"), PendingSharedLayout);
		PendingLayout = null;
		PendingSharedLayout = null;
	}

	private static void CreateTimestamp()
	{
		string executingAssemblyPath = Assembly.GetExecutingAssembly().Location;
		DateTime executingAssemblyLastWriteTime = File.GetLastWriteTimeUtc(executingAssemblyPath);

		string? directory = Path.GetDirectoryName(AssemblyModificationTimeFile);
		if (!string.IsNullOrEmpty(directory))
		{
			Directory.CreateDirectory(directory);
		}

		File.WriteAllText(AssemblyModificationTimeFile, executingAssemblyLastWriteTime.ToString("o"));
	}

	private static void CleanModules(bool cleanFramework, bool cleanTarget)
	{
		foreach (ModuleInfo module in ModuleUtilities.PackageToModuleInfo.Values)
		{
			if (!(module.IsPartOfEngine ? cleanFramework : cleanTarget))
			{
				continue;
			}

			FileExporter.CleanGeneratedFolder(module.Module.GetPackageOutputDirectory());

			if (module.IsPartOfEngine || module.IsEngineGlueUnit || !File.Exists(module.CsProjPath))
			{
				continue;
			}

			File.Delete(module.CsProjPath);
		}
	}
}

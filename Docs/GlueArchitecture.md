# C# glue: generation, assemblies, cache and loading

UnrealSharp turns every reflected native module of a UHT target into C# glue. One plugin copy is
often shared by several projects (an Engine-level plugin, or one plugin linked into many projects),
and each project enables different Engine plugins. The glue layout guarantees that:

- a project compiles against and loads exactly the glue of its own target;
- building one project never rewrites glue, framework assemblies or native binaries another project
  relies on;
- identical glue is compiled once and reused by every project and every rebuild;
- enabling or disabling a plugin recompiles only what that plugin changes, and a disabled plugin's
  glue can no longer be referenced or loaded.

## Assemblies

| Assembly | Contents | Identity | Built by |
| --- | --- | --- | --- |
| `UnrealSharp.dll` (framework) | Hand-written framework, UnrealSharp's required plugins and the engine modules the framework extends (`ModuleUtilities.FrameworkSeedModules`), closed over their glue references | Project independent | Framework build (stage 3), shared plugin output |
| `_EngineGlue.dll` (base unit) | Engine plugins enabled by default, Engine/Source modules outside the framework, and plugins they reference | Content hash | `GlueUnitCache` (stage 4), shared cache |
| Plugin units (`ChaosVehiclesPlugin.dll`, …) | One assembly per other Engine plugin the target enables; mutually referencing units are merged | Content hash | `GlueUnitCache` (stage 4), shared cache |
| Project glue | One assembly per project module or project plugin module, and engine modules a project extends with `ExtendModule` | Per project | MSBuild incremental build (stage 4) |

The framework must be one assembly because its hand-written code adds `partial` members to
generated types such as `AActor` and `UEnhancedInputComponent`. It is derived from fixed seeds and
the dependency closure of their reflected types, never from the plugins a project enables, so every
project produces the same framework sources and the shared `Binaries/Managed/UnrealSharp.dll`
(and `UnrealSharp.Editor.dll`, which compiles against it) is not rebuilt when you switch projects.

Optional engine glue has two tiers. Most projects share the default plugins, so they are compiled
together into one base unit: one assembly to load and one cache entry that every such project
reuses. Plugins a project chooses beyond the defaults are separate units, so enabling or disabling
one compiles that plugin alone, and switching back is a cache hit.

## Generation

UHT runs the exporter for the target. Each module writes to its own directory:

- framework modules: `<Plugin>/Intermediate/UnrealSharp/UHT/<TargetType>/<Module>` (shared);
- every other module: `<Project>/Intermediate/UnrealSharp/UHT/<TargetType>/<Module>`.

The `.uproject` and the project's `*.Target.cs` are export inputs, so changing the plugin selection
reruns the export even when no header changed. Header timestamps make the export incremental:

- a new project, or a changed plugin selection, exports incrementally; the sources and projects of
  modules that left the target are deleted (`FileExporter.RemoveDepartedOutputs`);
- a new generator or framework layout (`UnrealSharp.GlueLayout.json`, which records the generator)
  regenerates the shared framework sources; a target built by an older generator regenerates its
  own sources. Identical sources are never rewritten.

## Units and the content-addressed cache

`GlueUnit.Assign` groups the optional engine modules into units and orders them by dependency.
Unit projects are generated in `<Project>/Intermediate/UnrealSharp/UHT/<TargetType>/Units/<Unit>`
and reference each other with `ProjectReference`, so a packaging build compiles them from source in
the right order.

In the Editor, `GlueUnitCache` computes a Merkle hash per unit from:

- the content (not timestamps or absolute paths) of its generated and extension sources;
- the framework and analyzer assemblies, the shared build props and the .NET SDK;
- the target type, configuration, platform and architecture;
- the hashes of the units it references.

Compiled units are stored in `<Plugin>/Intermediate/UnrealSharp/GlueCache/<Unit>/<Hash>`. An entry
is published atomically (staging directory + rename) and never modified afterwards. A build:

1. hashes all units (file hashes are cached by size and modification time, so a no-op build only
   stats files);
2. compiles only missing units, in dependency waves, with `BuildProjectReferences=false`: present
   units are referenced as finished assemblies and are never rebuilt;
3. copies the project's units into `<Project>/Binaries/Managed/<tfm>` only when their hash changed
   (`UnrealSharp.GlueUnits.json` records them) and deletes units the project no longer has.

Project glue references units as assemblies (`HintPath`), so MSBuild never descends into the shared
unit projects. User projects reference exactly the target's glue (`UnrealSharp.References.targets`),
so code that uses a type of a plugin the project does not enable fails to compile. The runtime loads
`GlueCode.LoadOrder.json`, which lists exactly the units and project glue of the current target in
dependency order.

The cache is not pruned automatically. Deleting `GlueCache` is always safe; the next build recompiles
the missing units.

## Native side

The UnrealSharp native modules of an Engine-level plugin are shared by all projects. Their compile
definitions therefore contain nothing project specific: the UHT producer context that packaging
validates (`UNREALSHARP_UHT_CONTEXT_SHA256`, `UnrealSharp.TargetContext.json`) is only added for
project Game targets, which packaging builds.

## Packaging and distribution

Packaging (`PackageProject`, `BuildUserGlue`, WASM) builds the target's `Projects` from source: first
the units, then the project glue. A BuildPlugin distribution build also compiles units from source.

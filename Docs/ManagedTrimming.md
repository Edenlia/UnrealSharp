# Managed trimming for packaged games

`TrimManagedAssemblies` removes the engine wrappers a packaged game never uses from the UnrealSharp engine
bindings (`UnrealSharp.dll`) and the generated UHT glue (for example `_MergedEnginePlugin.dll` and the project's
`<Module>.dll` glue). These assemblies wrap every reflected engine class, struct, function and property, while a
game calls a small part of them.

Enable it in the project's `Config/UnrealSharp.Settings.json`:

```json
{
  "TrimManagedAssemblies": true,
  "TrimFramework": true
}
```

or pass `-TrimManagedAssemblies` to the `PackageProject` command. The setting applies to Game, Client and Server
targets and is ignored for Editor targets, which reload assemblies the linker cannot see.

## What is trimmed

| Runtime | Effect |
| --- | --- |
| `CoreClrHostFxr` (Win64, Mac) | ILLink links the bindings and glue in place after all managed projects are published. The framework, deps files, runtime configuration and load orders keep their layout. With `TrimFramework`, the framework is trimmed afterwards against the linked assemblies. |
| `NativeAot` (iOS, Android, Mac, Win64) | The bindings and glue are no longer passed as `TrimmerRootAssembly`. A generated root descriptor (`UnrealSharp.TrimRoots.xml`) roots what native code reaches by name, so ILC compiles only what the game uses. |
| `CoreClrEmbedded` (Wasm) | Not supported yet; the option logs a warning and keeps the assemblies whole. |

Game and plugin assemblies stay whole by default, together with everything they use. A project can opt in with
`<UnrealSharpTrimAssembly>true</UnrealSharpTrimAssembly>`, or keep a glue assembly whole with `false`. The other
UnrealSharp runtime assemblies (`UnrealSharp.Core`, `UnrealSharp.Binds`, `UnrealSharp.Log`,
`UnrealSharp.Plugins`) are small and stay whole.

## Roots

`ManagedTrimRoots` reads the attributes that UHT glue and the source generators already emit, without loading the
assemblies, and roots what native code and the runtime reach by name:

- Every `[UClass]` type and its constructors. Native code creates the managed object of any UObject it passes to
  managed code from the exact native class name (`UnrealSharpObject.Create`) and does not fall back to a base class.
- `[UInterface]` types and `Wrap`; `[UEnum]` types; delegates and their `__DelegateSignature` wrappers
  (`TDelegateBase` finds wrappers by name).
- `Invoke_` event invokers (`GetManagedMethod` walks the base types), hand-written `[UFunction]`s, `[UProperty]`
  members and `[UnmanagedCallersOnly]` entry points.
- `[NativeCallbacks]` tables, whose fields are enumerated during startup, and module initializers, which register
  managed types.
- C#-defined `[UStruct]`s: constructor, `ToNative` and fields, used by `InitializeStruct` for struct defaults.

Wrappers of native structs are kept only when managed code uses them. Native code never creates them through
reflection, and they are the largest part of the bindings (about 3,000 record structs with generated equality,
printing and marshalling). An unused native struct then has no managed type: `UScriptStruct.ManagedType` returns
null for it.

The few reflection calls at the native boundary carry `UnconditionalSuppressMessage` attributes that name the root
covering them. In the hostfxr link, any other trim warning fails packaging. NativeAOT keeps its existing behavior
of reporting trim warnings without failing.

## Code that needs its own roots

Code that looks up types or members of the engine bindings by a computed name, or loads assemblies that were not
published with the game, needs explicit roots: use static references, `DynamicDependency`, or an embedded
`ILLink.Descriptors.xml` in the project that owns the lookup.

## Results: Dripping, Development, arm64 (2026-11-22)

Managed payload of `Binaries/Managed` for Mac CoreClrHostFxr. "Without debug files" excludes `.pdb` and the .NET
debugger components, which `-nodebuginfo` does not stage.

| Configuration | Bindings + glue | Framework | Total | Without debug files |
| --- | ---: | ---: | ---: | ---: |
| Baseline | 38.3 MiB | 78.4 MiB | 154.0 MiB | 121.6 MiB |
| `TrimFramework` | 38.3 MiB | 24.1 MiB | 99.4 MiB | 67.0 MiB |
| `TrimManagedAssemblies` | 10.4 MiB | 78.4 MiB | 119.5 MiB | 93.8 MiB |
| Both | 10.4 MiB | 24.0 MiB | 64.7 MiB | **39.0 MiB (−68%)** |

`UnrealSharp.dll` 17.4 → 6.0 MB, `_MergedEnginePlugin.dll` 22.4 → 4.8 MB. Rooting every native struct as well, as
earlier prototypes did, leaves them at 11.8 and 16.1 MB.

NativeAOT native library:

| Platform | Baseline | Trimmed |
| --- | ---: | ---: |
| Mac (`Dripping.AOT.dylib`) | 133.8 MB | 26.6 MB (−80%) |
| iOS (`UnrealSharpAOT.framework`) | 130.2 MB | 25.7 MB (−80%) |

Whole Mac app: CoreClrHostFxr 1527.5 → 1438.0 MiB with both options; NativeAot 1889.2 → 1515.0 MiB (the staged
dSYM drops from 288 to 61 MB).

Packaged L_Entry, L_Level1_WP and L_Level4 ran for 90–120 s on Mac with both runtimes, with no UnrealSharp errors
and the same gameplay log output as the untrimmed packages. iOS was measured at publish time only.

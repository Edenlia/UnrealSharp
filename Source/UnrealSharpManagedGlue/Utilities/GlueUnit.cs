using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UnrealSharpManagedGlue.Utilities;

/// <summary>
/// One optional engine glue assembly.
///
/// Two tiers keep both the number of loaded assemblies and the cost of a plugin change small:
/// the base unit holds what nearly every project has (the plugins enabled by default and the
/// Engine/Source modules outside the framework); every other Engine plugin a project enables is
/// its own unit. Units whose modules reference each other are merged (a plugin that the default
/// plugins depend on therefore joins the base unit), so the unit graph is always acyclic and can be
/// compiled with ordinary project references.
/// </summary>
public sealed class GlueUnit
{
    // Not "UnrealSharp.*": analyzers treat those assemblies as part of the framework.
    public const string BaseUnitName = "_EngineGlue";

    public string Name { get; }
    public IReadOnlyList<ModuleInfo> Modules => _modules;
    /// <summary>Direct unit dependencies (acyclic).</summary>
    public IReadOnlyCollection<GlueUnit> Dependencies => _dependencies;
    public string CsProjPath { get; }
    public string Directory => Path.GetDirectoryName(CsProjPath)!;
    /// <summary>Content hash of every compile input, set by <see cref="GlueUnitCache"/>.</summary>
    public string Hash { get; internal set; } = string.Empty;

    private readonly List<ModuleInfo> _modules;
    private readonly HashSet<GlueUnit> _dependencies = new();

    private GlueUnit(string name, List<ModuleInfo> modules)
    {
        Name = name;
        _modules = modules;
        CsProjPath = Path.Combine(GeneratorStatics.Target.UnitsDirectory, name, name + ".csproj");
    }

    /// <summary>All units of this export in dependency order (dependencies first).</summary>
    public static IReadOnlyList<GlueUnit> All => _all;
    private static List<GlueUnit> _all = new();

    public static void Reset() => _all = new List<GlueUnit>();

    internal static void Assign(IEnumerable<ModuleInfo> allModules)
    {
        ModuleInfo[] modules = allModules.Where(module => module.IsEngineGlueUnit)
            .OrderBy(module => module.ModuleName, StringComparer.Ordinal).ToArray();

        // 1. Group: explicitly enabled Engine plugins by plugin name, everything else into the base unit.
        Dictionary<string, List<ModuleInfo>> groups = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<ModuleInfo, string> groupOf = new();
        foreach (ModuleInfo module in modules)
        {
            string group = module.IsEnginePlugin && module.PluginFile != null && !GeneratorStatics.PluginPolicy.IsEnabledByDefault(module.Module)
                ? Path.GetFileNameWithoutExtension(module.PluginFile)
                : BaseUnitName;
            if (!groups.TryGetValue(group, out List<ModuleInfo>? members)) groups[group] = members = new List<ModuleInfo>();
            members.Add(module);
            groupOf[module] = group;
        }

        Dictionary<string, HashSet<string>> edges = groups.Keys.ToDictionary(key => key, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        foreach (ModuleInfo module in modules)
        {
            foreach (ModuleInfo dependency in module.Dependencies)
            {
                if (dependency.IsExtendingModule) continue;
                if (!dependency.IsEngineGlueUnit)
                    throw new InvalidOperationException($"Engine glue module '{module.ModuleName}' depends on project glue '{dependency.ModuleName}'. Shared engine glue cannot reference project-specific glue.");
                if (groupOf[dependency] != groupOf[module]) edges[groupOf[module]].Add(groupOf[dependency]);
            }
        }

        // 2. Whatever the base references is present whenever the base is, i.e. in nearly every
        // project: fold that closure into the base so only real per-project choices stay separate.
        if (groups.ContainsKey(BaseUnitName))
        {
            HashSet<string> closure = new(StringComparer.OrdinalIgnoreCase);
            Stack<string> pending = new(edges[BaseUnitName]);
            while (pending.TryPop(out string? group))
            {
                if (string.Equals(group, BaseUnitName, StringComparison.OrdinalIgnoreCase) || !closure.Add(group)) continue;
                foreach (string next in edges[group]) pending.Push(next);
            }
            foreach (string group in closure)
            {
                groups[BaseUnitName].AddRange(groups[group]);
                foreach (ModuleInfo module in groups[group]) groupOf[module] = BaseUnitName;
                edges[BaseUnitName].UnionWith(edges[group]);
                groups.Remove(group);
                edges.Remove(group);
            }
            edges[BaseUnitName].RemoveWhere(group => closure.Contains(group) || string.Equals(group, BaseUnitName, StringComparison.OrdinalIgnoreCase));
            foreach (HashSet<string> targets in edges.Values)
                if (targets.RemoveWhere(closure.Contains) > 0) targets.Add(BaseUnitName);
            if (closure.Count > 0)
                ConsoleUtilities.Log($"Engine glue unit '{BaseUnitName}' includes {closure.Count} plugins the default plugins reference: {string.Join(", ", closure.OrderBy(name => name, StringComparer.Ordinal))}.");
        }

        // 3. Collapse dependency cycles (Tarjan), which yields components in reverse topological order.
        List<List<string>> components = StronglyConnectedComponents(edges);
        Dictionary<string, GlueUnit> unitOfGroup = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reserved = new(ModuleUtilities.PackageToModuleInfo.Values.Where(module => !module.IsEngineGlueUnit)
            .Select(module => module.ModuleName), StringComparer.OrdinalIgnoreCase) { "UnrealSharp" };
        List<GlueUnit> ordered = new();
        foreach (List<string> component in components)
        {
            component.Sort(StringComparer.Ordinal);
            string name = component.Contains(BaseUnitName, StringComparer.OrdinalIgnoreCase) ? BaseUnitName : string.Join("_", component);
            if (reserved.Contains(name))
                throw new InvalidOperationException($"Engine glue unit '{name}' collides with the glue assembly of another module. Rename the native module.");
            GlueUnit unit = new(name, component.SelectMany(group => groups[group]).OrderBy(module => module.ModuleName, StringComparer.Ordinal).ToList());
            if (component.Count > 1)
                ConsoleUtilities.Log($"Engine glue unit '{name}' includes {string.Join(", ", component.Where(group => group != name))}: their modules reference each other.");
            foreach (string group in component) unitOfGroup[group] = unit;
            ordered.Add(unit);
        }

        foreach (GlueUnit unit in ordered)
        {
            foreach (ModuleInfo module in unit._modules)
            {
                module.Unit = unit;
                foreach (string dependency in edges[groupOf[module]])
                {
                    GlueUnit target = unitOfGroup[dependency];
                    if (target != unit) unit._dependencies.Add(target);
                }
            }
        }

        _all = ordered;
    }

    private static List<List<string>> StronglyConnectedComponents(Dictionary<string, HashSet<string>> edges)
    {
        // Iterative Tarjan: deep plugin chains must not exhaust the UBT thread stack.
        Dictionary<string, int> index = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> lowLink = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> onStack = new(StringComparer.OrdinalIgnoreCase);
        Stack<string> stack = new();
        List<List<string>> result = new();
        int next = 0;

        foreach (string root in edges.Keys.OrderBy(key => key, StringComparer.Ordinal))
        {
            if (index.ContainsKey(root)) continue;
            Stack<(string Node, IEnumerator<string> Children)> work = new();
            Visit(root);
            while (work.Count > 0)
            {
                (string node, IEnumerator<string> children) = work.Peek();
                if (children.MoveNext())
                {
                    string child = children.Current;
                    if (!index.ContainsKey(child)) Visit(child);
                    else if (onStack.Contains(child)) lowLink[node] = Math.Min(lowLink[node], index[child]);
                    continue;
                }

                work.Pop();
                if (work.Count > 0)
                {
                    string parent = work.Peek().Node;
                    lowLink[parent] = Math.Min(lowLink[parent], lowLink[node]);
                }

                if (lowLink[node] != index[node]) continue;
                List<string> component = new();
                string member;
                do
                {
                    member = stack.Pop();
                    onStack.Remove(member);
                    component.Add(member);
                } while (!string.Equals(member, node, StringComparison.OrdinalIgnoreCase));
                result.Add(component);
            }

            void Visit(string node)
            {
                index[node] = lowLink[node] = next++;
                stack.Push(node);
                onStack.Add(node);
                work.Push((node, edges[node].OrderBy(key => key, StringComparer.Ordinal).GetEnumerator()));
            }
        }

        return result;
    }
}

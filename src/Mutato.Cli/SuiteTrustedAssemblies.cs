using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Mutato.Cli;

/// <summary>
/// Hands the suite the <c>TRUSTED_PLATFORM_ASSEMBLIES</c> list its own launch would (#766). A `dotnet test` of the test
/// project starts the runtime with the TEST's deps.json, so the list is the framework plus the suite's deps closure.
/// The worker is <c>dotnet exec Mutato.Cli.dll</c>, so the host filled it from MUTATO's deps.json instead, and a suite
/// that builds a Roslyn compilation from it (most source-generator and analyzer test suites) could not see its own
/// target: Moq.AutoMocker's generator tests went 96/154 red at baseline with 14–15 compile errors each.
/// <para>
/// Only the AppContext value changes. The runtime binds from the copy it was handed at startup, so mutato's own
/// assemblies keep resolving as before; what reads the value afterwards is code asking which assemblies the
/// application trusts (the suite, and test adapters such as MSTest's and xunit's), and `dotnet test` would hand them
/// the suite's list.
/// </para>
/// </summary>
internal static class SuiteTrustedAssemblies
{
    private const string Key = "TRUSTED_PLATFORM_ASSEMBLIES";

    /// <summary>Replace the worker's list with the suite's. Leaves it alone when the suite's closure can't be read.
    /// Call once, after anything that wants the list the runtime binds from (<see cref="LastChanceResolver"/>'s bind
    /// trace) and before any host loads the suite.</summary>
    public static void Install(string testDll)
    {
        if (Build(testDll, AppContext.GetData(Key) as string, RuntimeEnvironment.GetRuntimeDirectory()) is { } list)
        {
            AppContext.SetData(Key, list);
        }
    }

    /// <summary>The suite's list: the shared-framework entries of <paramref name="workerTpa"/> (the frameworks the
    /// worker runs on, which carry the suite's extra ones, see <c>WorkerPool.BuildWorkerRuntimeConfig</c>) plus the
    /// suite's deps closure. Where both name an assembly, the higher assembly version wins, the framework's on a tie,
    /// as the host's own resolution does. Null when the suite yields nothing.</summary>
    internal static string? Build(string testDll, string? workerTpa, string runtimeDir)
    {
        if (SuiteClosure(testDll) is not { Count: > 0 } suite)
        {
            return null;
        }

        // <dotnet>/shared/Microsoft.NETCore.App/<version>/ → <dotnet>/shared/. Every framework the worker runs on is
        // a folder under it; anything else in the worker's list is mutato's own.
        var shared = Path.GetDirectoryName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(runtimeDir)));
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        if (shared is not null)
        {
            var prefix = shared + Path.DirectorySeparatorChar;
            foreach (var path in (workerTpa ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (path.StartsWith(prefix, StringComparison.Ordinal) && byName.TryAdd(SimpleName(path), path))
                {
                    order.Add(SimpleName(path));
                }
            }
        }

        foreach (var path in suite)
        {
            var name = SimpleName(path);
            if (!byName.TryGetValue(name, out var framework))
            {
                byName[name] = path;
                order.Add(name);
            }
            else if (VersionOf(path) > VersionOf(framework))
            {
                byName[name] = path;
            }
        }

        return string.Join(Path.PathSeparator, order.Select(n => byName[n]));
    }

    /// <summary>The managed assemblies the suite's deps.json names, resolved to files the way the host resolves them
    /// (RID fallback included), through <see cref="System.Runtime.Loader.AssemblyDependencyResolver"/>. With no
    /// deps.json, every .dll beside the tests, as the host does for an app without one.</summary>
    internal static List<string>? SuiteClosure(string testDll)
    {
        var dir = Path.GetDirectoryName(testDll)!;
        var deps = Path.ChangeExtension(testDll, ".deps.json");
        try
        {
            if (!File.Exists(deps))
            {
                return [.. Directory.EnumerateFiles(dir, "*.dll")];
            }

            if (SuiteNativeLibraries.TryResolver(testDll) is not { } resolver)
            {
                return null;
            }

            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in RuntimeAssetNames(deps))
            {
                if (seen.Add(name) && resolver.ResolveAssemblyToPath(new AssemblyName(name)) is { } path
                    && File.Exists(path))
                {
                    found.Add(path);
                }
            }

            return found;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The simple names of every runtime assembly in a deps.json's target: each library's <c>runtime</c>
    /// assets and its RID-specific <c>runtimeTargets</c> of asset type runtime (the resolver picks which RID).</summary>
    private static IEnumerable<string> RuntimeAssetNames(string depsJson)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(depsJson));
        var root = doc.RootElement;
        if (!root.TryGetProperty("runtimeTarget", out var rt) || !rt.TryGetProperty("name", out var targetName)
            || !root.TryGetProperty("targets", out var targets)
            || !targets.TryGetProperty(targetName.GetString() ?? "", out var target))
        {
            return [];
        }

        var names = new List<string>();
        foreach (var lib in target.EnumerateObject())
        {
            if (lib.Value.TryGetProperty("runtime", out var runtime))
            {
                names.AddRange(runtime.EnumerateObject().Select(a => SimpleName(a.Name)));
            }

            if (lib.Value.TryGetProperty("runtimeTargets", out var ridAssets))
            {
                names.AddRange(ridAssets.EnumerateObject()
                    .Where(a => a.Value.TryGetProperty("assetType", out var t) && t.GetString() == "runtime")
                    .Select(a => SimpleName(a.Name)));
            }
        }

        return names;
    }

    private static string SimpleName(string path) => Path.GetFileNameWithoutExtension(path);

    private static Version VersionOf(string path)
    {
        try
        {
            return AssemblyName.GetAssemblyName(path).Version ?? new Version();
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException
            or ArgumentException)
        {
            return new Version();
        }
    }
}

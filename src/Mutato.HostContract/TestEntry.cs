using System.Reflection;

namespace Mutato.HostContract;

/// <summary>How a driver finds the suite's own assembly: the process's entry assembly, since the agent runs inside the
/// suite's own app (<c>dotnet exec tests.dll</c>). Anywhere else (a test of a driver), a copy loaded by the caller is
/// made the entry assembly, since framework adapters find the tests there (MTP's, by IL), through .NET 10's
/// <c>Assembly.SetEntryAssembly</c>, reached by reflection so the drivers build for net8.0.</summary>
public static class TestEntry
{
    /// <summary>The name of the agent's driver context, which answers every reference with the suite's
    /// own copy from the default context. A driver loading a suite file asks it by name, so the file is never loaded
    /// a second time beside the suite's.</summary>
    public const string SuiteBoundContext = "mutato-suite-bound";

    /// <param name="repoint">Make a loaded copy the entry assembly. The NUnit host never has.</param>
    public static Assembly Load(string testPath, Func<string, Assembly> load, bool repoint = true)
    {
        var path = Path.GetFullPath(testPath);
        if (Assembly.GetEntryAssembly() is { IsDynamic: false } entry
            && string.Equals(entry.Location, path,
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
        {
            return entry;
        }

        var loaded = load(path);
        if (!repoint)
        {
            return loaded;
        }

        typeof(Assembly).GetMethod(
            "SetEntryAssembly",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(Assembly)])?.Invoke(null, [loaded]);
        return loaded;
    }
}

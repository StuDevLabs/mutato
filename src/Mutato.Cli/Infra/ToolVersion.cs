using System.Reflection;

namespace Mutato.Cli.Infra;

internal static class ToolVersion
{
    /// <summary>This mutato's package version, without the commit a build appends after a <c>+</c>.</summary>
    public static string Current
    {
        get;
    } = (typeof(ToolVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "0.0.0").Split('+')[0];
}

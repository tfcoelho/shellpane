using System.Reflection;

namespace Shellpane.App.Services;

/// <summary>Which build this is: version, the commit it was built from and when, e.g. "0.1.0, build 5e106a2 (21 Dec 2026, 10:00 UTC)".</summary>
public static class BuildInfo
{
    public static string Describe { get; } = Make();

    static string Make()
    {
        var assembly = typeof(BuildInfo).Assembly;
        var version = assembly.GetName().Version?.ToString(3) ?? "?";
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = informational.IndexOf('+');
        var commit = plus >= 0 ? informational[(plus + 1)..] : "";
        var date = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildDate")?.Value;
        var text = version;
        if (commit.Length > 0) text += $", build {commit[..Math.Min(7, commit.Length)]}";
        if (date != null) text += $" ({date})";
        return text;
    }
}

using System.Reflection;

namespace ScreenRecorder.Core;

/// <summary>The product version, taken from the git tag at build time (see Directory.Build.props) and shared by every executable.</summary>
public static class AppVersion
{
    private static readonly (string Version, string? Commit) Parsed = Parse(
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>Semantic version, e.g. "0.3.0", or "0.3.1-alpha.0.4" four commits after that tag.</summary>
    public static string Version => Parsed.Version;

    /// <summary>Short hash of the commit this was built from, or null when built outside git.</summary>
    public static string? Commit => Parsed.Commit;

    /// <summary>Version with the commit, e.g. "0.2.0 (7ae6040)".</summary>
    public static string Display => Commit is null ? Version : $"{Version} ({Commit})";

    internal static (string Version, string? Commit) Parse(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational)) return ("0.0.0", null);
        int plus = informational.IndexOf('+');
        if (plus < 0) return (informational, null);
        var commit = informational[(plus + 1)..];
        return (informational[..plus], commit.Length == 0 ? null : commit[..Math.Min(7, commit.Length)]);
    }
}

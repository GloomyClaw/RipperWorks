using System.Reflection;

namespace RipperWorks.App.Services.AppUpdates;

internal static class AppReleaseVersion
{
    internal static string InstalledText { get; } = typeof(AppReleaseVersion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "—";

    internal static Version? Parse(string? value)
    {
        if (value is null || value.Length is < 5 or > 32)
            return null;
        if (!Version.TryParse(value, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != value)
            return null;
        return version;
    }
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace RipperWorks.Core;

public static class RipperWorksSettingsSchema
{
    public const int CurrentVersion = 1;
}

public static class SupportedLanguages
{
    public const string Russian = "ru-RU";
    public const string English = "en-US";

    private static readonly Regex LanguageId = new(
        @"\A[A-Za-z]{2,3}(?:-[A-Za-z]{4})?(?:-(?:[A-Za-z]{2}|[0-9]{3}))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> KnownLanguages = CultureInfo
        .GetCultures(CultureTypes.NeutralCultures | CultureTypes.SpecificCultures)
        .Select(culture => culture.Name).Where(name => name.Length > 0)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsBuiltIn(string? value) => value is Russian or English;

    // Syntax and canonical identity only. The session catalog checks availability.
    public static string? Normalize(string? value)
    {
        if (value is null || value.Length is < 2 or > 12 || !LanguageId.IsMatch(value))
            return null;
        try
        {
            var canonical = CultureInfo.GetCultureInfo(value).Name;
            // ICU can enumerate zh-Hans-CN without listing the recognized zh-CN ID.
            // Keep the published package identity distinct from the script-qualified ID.
            if (value.Equals("zh-CN", StringComparison.OrdinalIgnoreCase))
                return "zh-CN";
            return IsBuiltIn(canonical) || KnownLanguages.Contains(canonical) ? canonical : null;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }
}

public static class SupportedThemes
{
    public const string System = "System";
    public const string Light = "Light";
    public const string Dark = "Dark";

    public static bool IsSupported(string? value) =>
        value is System or Light or Dark;
}

public enum NexusBrowserMode
{
    Internal,
    External
}

public sealed record RipperWorksSettings
{
    public int SchemaVersion { get; init; } =
        RipperWorksSettingsSchema.CurrentVersion;
    public string Cyberpunk2077Root { get; init; } = string.Empty;
    public string LibraryRoot { get; init; } = string.Empty;
    public string Language { get; init; } = SupportedLanguages.Russian;
    public string Theme { get; init; } = SupportedThemes.System;
    public string DownloaderTempRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData),
        "RipperWorks",
        "Downloads");
    public int ConcurrentDownloads { get; init; } = 2;
    public NexusBrowserMode NexusBrowser { get; init; } =
        NexusBrowserMode.Internal;
}

public interface ISettingsSnapshotProvider
{
    RipperWorksSettings Current { get; }
    event EventHandler<RipperWorksSettings>? SnapshotChanged;
}

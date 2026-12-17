using System.Collections.Frozen;

namespace RipperWorks.App.Services;

internal sealed record LanguagePackage(
    string LanguageId,
    string NativeName,
    string DisplayName,
    Version PackageVersion,
    string Author,
    FrozenDictionary<string, string> Strings,
    int IgnoredStrings)
{
    internal LanguagePackageCompatibility? Compatibility { get; init; }
    internal string? ContentDigest { get; init; }
    internal string? OfficialDigest { get; init; }
}

internal sealed record LanguagePackageCompatibility(Version Minimum, Version? MaximumExclusive)
{
    internal bool Accepts(Version? version) => version is not null && version >= Minimum &&
        (MaximumExclusive is null || version < MaximumExclusive);
}

internal enum LanguagePackageIssue
{
    InvalidJson,
    InvalidMetadata,
    DuplicateKey,
    UnsupportedFormat,
    Incompatible,
    BuiltIn,
    Limits,
    UnsafePath,
    StorageError,
    OlderVersion,
    OfficialConflict
}

internal sealed class LanguagePackageException(LanguagePackageIssue issue)
    : Exception(issue.ToString())
{
    public LanguagePackageIssue Issue { get; } = issue;
}

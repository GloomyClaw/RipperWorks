using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RipperWorks.Core;

namespace RipperWorks.App.Services.OfficialLanguages;

internal enum OfficialLanguageIssue
{
    KeyUnavailable, Offline, Timeout, RateLimited, Unavailable, UnsafeRoute, TooLarge, StaleOrigin,
    InvalidCatalog, BadSignature, Replay, Downgrade, SelectionChanged, BadPackage, Storage, Busy
}

internal sealed class OfficialLanguageException(OfficialLanguageIssue issue) : Exception(issue.ToString())
{
    internal OfficialLanguageIssue Issue { get; } = issue;
}

internal sealed record OfficialLanguageEntry(string Id, string NativeName, string DisplayName, string Author,
    Version Version, int PackageFormat, int KeySchema, LanguagePackageCompatibility Compatibility, string Artifact,
    int Size, string Digest, int? Translated, int? Total)
{
    internal bool IsCompatible(Version? appVersion) => PackageFormat == LanguagePackageParser.CurrentFormatVersion &&
        KeySchema == LanguagePackageParser.CurrentKeySchema && Compatibility.Accepts(appVersion);

    internal void MatchPackage(LanguagePackage package)
    {
        if (package.LanguageId != Id || package.PackageVersion != Version || package.NativeName != NativeName ||
            package.DisplayName != DisplayName || package.Author != Author || package.Compatibility != Compatibility ||
            package.IgnoredStrings != 0 || (Translated is { } count && package.Strings.Count != count))
            throw new OfficialLanguageException(OfficialLanguageIssue.BadPackage);
    }
}

internal sealed record SignedLanguageCatalog(long Sequence, string Digest, IReadOnlyList<OfficialLanguageEntry> Entries)
{
    internal const int MaximumBytes = 256 * 1024;
    internal const int MaximumEntries = 128;
    internal const string Repository = "GloomyClaw/RipperWorks";
    internal const string Branch = "language-catalog-v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static ReadOnlySpan<byte> Domain => "RipperWorks|OfficialLanguageCatalog|format-1\n"u8;

    internal static byte[] SigningBytes(ReadOnlySpan<byte> catalog)
    {
        var buffer = new byte[Domain.Length + catalog.Length];
        Domain.CopyTo(buffer);
        catalog.CopyTo(buffer.AsSpan(Domain.Length));
        return buffer;
    }

    internal static ECDsa OpenKey(byte[] spki)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(spki, out var length);
            if (length != spki.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
                throw new CryptographicException("LanguageCatalogPin");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    internal static SignedLanguageCatalog Verify(byte[] data, byte[] signature, byte[] spki)
    {
        if (data.Length is 0 or > MaximumBytes || signature.Length != 64)
            throw new OfficialLanguageException(OfficialLanguageIssue.BadSignature);
        try
        {
            using var key = OpenKey(spki);
            if (!key.VerifyData(SigningBytes(data), signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new OfficialLanguageException(OfficialLanguageIssue.BadSignature);
        }
        catch (CryptographicException) { throw new OfficialLanguageException(OfficialLanguageIssue.BadSignature); }

        try
        {
            _ = StrictUtf8.GetCharCount(data);
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 5 });
            var root = LanguagePackageParser.ReadObject(json.RootElement, 5);
            if (LanguagePackageParser.Integer(root, "format") != 1 ||
                LanguagePackageParser.Text(root, "repository", 80) != Repository ||
                LanguagePackageParser.Text(root, "channel", 40) != Branch ||
                !root.GetValueOrDefault("sequence").TryGetInt64(out var sequence) || sequence <= 0 ||
                root.GetValueOrDefault("packages") is not { ValueKind: JsonValueKind.Array } array ||
                array.GetArrayLength() > MaximumEntries)
                throw new OfficialLanguageException(OfficialLanguageIssue.InvalidCatalog);
            var entries = array.EnumerateArray().Select(ReadEntry).ToArray();
            if (entries.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() != entries.Length)
                throw new OfficialLanguageException(OfficialLanguageIssue.InvalidCatalog);
            return new(sequence, Convert.ToHexString(SHA256.HashData(data)), Array.AsReadOnly(entries));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException or LanguagePackageException)
        { throw new OfficialLanguageException(OfficialLanguageIssue.InvalidCatalog); }
    }

    private static OfficialLanguageEntry ReadEntry(JsonElement item)
    {
        var fields = LanguagePackageParser.ReadObject(item, 12);
        var id = LanguagePackageParser.Text(fields, "languageId", 12);
        var version = LanguagePackageParser.ReadVersion(fields, "packageVersion");
        var artifact = LanguagePackageParser.Text(fields, "artifact", 96);
        var sha = LanguagePackageParser.Text(fields, "sha256", 64);
        var size = LanguagePackageParser.Integer(fields, "bytes");
        var format = LanguagePackageParser.Integer(fields, "packageFormatVersion");
        var schema = LanguagePackageParser.Integer(fields, "keySchemaVersion");
        if (SupportedLanguages.Normalize(id) != id || SupportedLanguages.IsBuiltIn(id) ||
            artifact != $"packages/{id}/{version.ToString(3)}.json" || !IsDigest(sha) ||
            size is <= 0 or > LanguagePackageParser.MaximumBytes || format < 1 || schema < 1)
            throw new OfficialLanguageException(OfficialLanguageIssue.InvalidCatalog);

        int? translated = null, total = null;
        if (fields.TryGetValue("coverage", out var coverage))
        {
            var counts = LanguagePackageParser.ReadObject(coverage, 2);
            translated = LanguagePackageParser.Integer(counts, "translated");
            total = LanguagePackageParser.Integer(counts, "total");
            if (translated < 0 || total is <= 0 or > LanguagePackageParser.MaximumStrings || translated > total)
                throw new OfficialLanguageException(OfficialLanguageIssue.InvalidCatalog);
        }
        return new(id, LanguagePackageParser.Text(fields, "nativeName", 80),
            LanguagePackageParser.Text(fields, "displayName", 80), LanguagePackageParser.Text(fields, "author", 120),
            version, format, schema, LanguagePackageParser.ReadCompatibility(fields.GetValueOrDefault("compatibility")),
            artifact, size, sha, translated, total);
    }

    internal static bool IsDigest(string? text) => text is { Length: 64 } && text.All(ch => ch is >= '0' and <= '9' or >= 'A' and <= 'F');
}

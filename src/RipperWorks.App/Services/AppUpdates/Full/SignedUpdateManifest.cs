using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed record SignedUpdateManifest(Version Version, Version MinimumVersion, long Sequence,
    long ReleaseId, string SourceCommit, long AssetId, string ArchiveName, long ArchiveSize, string ArchiveSha256,
    IReadOnlyDictionary<string, UpdateFile> Files, DateTimeOffset IssuedUtc)
{
    internal const int MaximumBytes = 1024 * 1024;
    internal const string DataContract = "RipperWorks-data-1";
    internal const int ApplyProtocol = 1;

    internal static byte[]? ReadPinnedKey(Assembly assembly)
    {
        using var stream = assembly.GetManifestResourceStream("RipperWorks.Update.TrustedKey");
        if (stream is null || stream.Length is < 64 or > 512)
            return null;
        var key = new byte[(int)stream.Length];
        stream.ReadExactly(key);
        return key;
    }

    internal static SignedUpdateManifest Verify(byte[] payload, byte[] signature, byte[] trustedKey,
        Version? installed, DateTimeOffset now)
    {
        VerifySignature(payload, signature, trustedKey);
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
        var root = Fields(document.RootElement, "format", "repository", "product", "channel", "platform", "dataContract",
            "version", "minimumVersion", "sequence", "releaseId", "sourceCommit", "issuedUtc", "applyProtocol", "archive", "files");
        if (Number(root, "format", 2, 2) != 2 || Number(root, "applyProtocol", ApplyProtocol, ApplyProtocol) != ApplyProtocol ||
            String(root, "repository") != GitHubRelease.Repository ||
            String(root, "product") != "RipperWorks" || String(root, "channel") != "stable" ||
            String(root, "platform") != "win-x64" || String(root, "dataContract") != DataContract)
            throw new InvalidDataException("UpdateManifestContract");

        var version = AppReleaseVersion.Parse(String(root, "version"));
        var minimum = AppReleaseVersion.Parse(String(root, "minimumVersion"));
        if (version is null || minimum is null || minimum >= version ||
            installed is not null && (version <= installed || installed < minimum))
            throw new InvalidDataException("UpdateVersion");
        var issued = Timestamp(root, "issuedUtc");
        if (issued > now.AddMinutes(5))
            throw new InvalidDataException("UpdateManifestTime");

        var commit = String(root, "sourceCommit");
        if (commit.Length != 40 || !commit.All(c => char.IsAsciiHexDigitLower(c)))
            throw new InvalidDataException("UpdateSourceCommit");
        var archive = Fields(root["archive"], "id", "name", "size", "sha256");
        var name = String(archive, "name");
        if (name != $"RipperWorks-v{version.ToString(3)}-win-x64.zip")
            throw new InvalidDataException("UpdateArchiveIdentity");
        return new(version, minimum, Number(root, "sequence", 1, long.MaxValue), Number(root, "releaseId", 1, long.MaxValue),
            commit, Number(archive, "id", 1, long.MaxValue), name, Number(archive, "size", 1, GitHubRelease.MaximumArchiveSize),
            Hash(archive, "sha256"), UpdateInventory.Parse(root["files"]), issued);
    }

    internal void RequireSelection(GitHubRelease release, byte[] payload, byte[] signature, DateTimeOffset now)
    {
        if (!release.Immutable || release.PublishedUtc is not { } published || published > now.AddMinutes(5) ||
            IssuedUtc > published.AddMinutes(5) || published - IssuedUtc > TimeSpan.FromDays(7) ||
            release.Package is not { } archive || release.Manifest is not { } manifest || release.Signature is not { } signed ||
            release.Id != ReleaseId || release.Version != Version ||
            archive.Id != AssetId || archive.Name != ArchiveName || archive.Size != ArchiveSize || archive.Digest != ArchiveSha256 ||
            manifest.Size != payload.Length || manifest.Digest != Convert.ToHexString(SHA256.HashData(payload)) ||
            signed.Size != signature.Length || signed.Digest != Convert.ToHexString(SHA256.HashData(signature)))
            throw new InvalidDataException("UpdateSelectionMismatch");
    }

    internal static void VerifySignature(byte[] payload, byte[] signature, byte[] trustedKey)
    {
        if (payload.Length is 0 or > MaximumBytes || signature.Length != 64 || trustedKey.Length is < 64 or > 512)
            throw new InvalidDataException("UpdateSignatureShape");
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(trustedKey, out var consumed);
        if (consumed != trustedKey.Length || ecdsa.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("UpdateSignature");
    }

    internal static Dictionary<string, JsonElement> Fields(JsonElement item, params string[] expected)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("UpdateManifestObject");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in item.EnumerateObject())
            if (!expected.Contains(member.Name, StringComparer.Ordinal) || !fields.TryAdd(member.Name, member.Value))
                throw new InvalidDataException("UpdateManifestField");
        if (fields.Count != expected.Length)
            throw new InvalidDataException("UpdateManifestMissingField");
        return fields;
    }

    internal static string String(Dictionary<string, JsonElement> fields, string key) =>
        fields[key].ValueKind == JsonValueKind.String ? fields[key].GetString()! : throw new InvalidDataException("UpdateManifestString");

    internal static long Number(Dictionary<string, JsonElement> fields, string key, long minimum, long maximum) =>
        fields[key].ValueKind == JsonValueKind.Number && fields[key].TryGetInt64(out var number) && number >= minimum && number <= maximum
            ? number : throw new InvalidDataException("UpdateManifestNumber");

    internal static string Hash(Dictionary<string, JsonElement> fields, string key)
    {
        var value = String(fields, key);
        return value.Length == 64 && value.All(char.IsAsciiHexDigitUpper)
            ? value : throw new InvalidDataException("UpdateManifestHash");
    }

    private static DateTimeOffset Timestamp(Dictionary<string, JsonElement> fields, string key) =>
        DateTimeOffset.TryParseExact(String(fields, key), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var moment) ? moment : throw new InvalidDataException("UpdateManifestTimestamp");
}

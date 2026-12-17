using System.Text.Json;
using System.Globalization;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed record GitHubReleaseAsset(long Id, string Name, long Size, string? Digest = null);

internal sealed record GitHubRelease(Version Version, long Id, string Notes, Uri Page,
    GitHubReleaseAsset? Package, GitHubReleaseAsset? Manifest, GitHubReleaseAsset? Signature,
    bool Immutable = false, DateTimeOffset? PublishedUtc = null)
{
    internal const string Repository = "GloomyClaw/RipperWorks";
    internal const string Website = "https://github.com/" + Repository;
    internal const string Api = "https://api.github.com/repos/" + Repository;
    internal const long MaximumArchiveSize = 512L * 1024 * 1024;

    internal static GitHubRelease Parse(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = Object(document.RootElement);
        if (!root.TryGetValue("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !root.TryGetValue("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False)
            throw new JsonException();
        var tag = String(root, "tag_name");
        var version = tag.StartsWith('v') ? AppReleaseVersion.Parse(tag[1..]) : null;
        var id = PositiveNumber(root, "id");
        var page = $"{Website}/releases/tag/{tag}";
        if (version is null || String(root, "html_url") != page ||
            String(root, "url") != $"{Api}/releases/{id}" ||
            String(root, "assets_url") != $"{Api}/releases/{id}/assets")
            throw new JsonException();

        if (!root.TryGetValue("assets", out var assets) || assets.ValueKind != JsonValueKind.Array ||
            assets.GetArrayLength() > 64)
            throw new JsonException();
        var archive = $"RipperWorks-{tag}-win-x64.zip";
        var manifest = archive + ".manifest.json";
        var signature = manifest + ".sig";
        var found = new Dictionary<string, GitHubReleaseAsset>(StringComparer.Ordinal);
        var assetIds = new HashSet<long>();
        foreach (var item in assets.EnumerateArray())
        {
            var asset = Object(item);
            var name = String(asset, "name");
            var assetId = PositiveNumber(asset, "id");
            if (!assetIds.Add(assetId))
                throw new JsonException();
            if (name != archive && name != manifest && name != signature)
            {
                if (name.Equals(archive, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(manifest, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(signature, StringComparison.OrdinalIgnoreCase))
                    throw new JsonException();
                continue;
            }

            var length = PositiveNumber(asset, "size");
            var contentType = String(asset, "content_type");
            var rightType = name == archive ? contentType is "application/zip" or "application/octet-stream"
                : name == manifest ? contentType is "application/json" or "application/octet-stream"
                : contentType == "application/octet-stream";
            if (String(asset, "state") != "uploaded" || !rightType ||
                String(asset, "url") != $"{Api}/releases/assets/{assetId}" ||
                String(asset, "browser_download_url") != $"{Website}/releases/download/{tag}/{name}" ||
                length > (name == archive ? MaximumArchiveSize : name == manifest ? 1024 * 1024 : 64) ||
                !found.TryAdd(name, new GitHubReleaseAsset(assetId, name, length, Digest(asset))))
                throw new JsonException();
        }

        var notes = root.TryGetValue("body", out var body) && body.ValueKind == JsonValueKind.String
            ? body.GetString()! : string.Empty;
        // Plain text only: never render Markdown, HTML, external images or clickable body links.
        notes = new string(notes.Take(16000).Where(ch =>
            !char.IsControl(ch) || ch is '\n' or '\r' or '\t').ToArray());
        var immutable = root.TryGetValue("immutable", out var flag) && flag.ValueKind == JsonValueKind.True;
        DateTimeOffset? published = root.TryGetValue("published_at", out var publication) &&
            publication.ValueKind == JsonValueKind.String && DateTimeOffset.TryParseExact(publication.GetString(),
                "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp) ? stamp : null;
        return new(version, id, notes, new Uri(page), found.GetValueOrDefault(archive),
            found.GetValueOrDefault(manifest), found.GetValueOrDefault(signature), immutable, published);
    }

    private static string? Digest(Dictionary<string, JsonElement> asset)
    {
        var value = asset.TryGetValue("digest", out var digest) && digest.ValueKind == JsonValueKind.String
            ? digest.GetString() : null;
        return value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal) &&
            value.AsSpan(7).ToArray().All(char.IsAsciiHexDigit) ? value[7..].ToUpperInvariant() : null;
    }

    private static Dictionary<string, JsonElement> Object(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException();
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in element.EnumerateObject())
            if (!properties.TryAdd(item.Name, item.Value))
                throw new JsonException();
        return properties;
    }

    private static string String(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new JsonException();

    private static long PositiveNumber(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number > 0 ? number : throw new JsonException();
}

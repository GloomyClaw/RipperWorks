using System.Globalization;
using System.Text.Json;
using RipperWorks.Core;
using static RipperWorks.Downloader.NexusAuthorizedReadTransport;

namespace RipperWorks.Downloader;

internal static class NexusReadResponse
{
    internal static NexusAdultContentClassification GraphMod(JsonElement root, long modId) =>
        GraphModData(GraphTarget(root, "mod"), modId);

    internal static (NexusAdultContentClassification Classification, bool? Legacy) FileProbeSelector(JsonElement root, long modId)
    {
        var mod = GraphTarget(root, "mod");
        var legacy = mod.TryGetProperty("legacyModRequirementsEnabled", out var field) ? field.ValueKind : JsonValueKind.Null;
        return (GraphModData(mod, modId, fileProbe: true), legacy switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => throw Invalid()
        });
    }

    internal static void RequireProtectedLegacyRoot(JsonElement root, long modId)
    {
        var mod = GraphTarget(root, "mod");
        Object(mod, "gameId", "modId", "adultContent", "game", "version", "legacyModRequirementsEnabled", "modRequirements");
        if (Number(mod, "modId") != modId || Number(mod, "gameId") != GameId ||
            Field(mod, "adultContent").ValueKind != JsonValueKind.True ||
            Field(mod, "legacyModRequirementsEnabled").ValueKind != JsonValueKind.True)
            throw Invalid();
        Game(mod);
        var requirements = Field(mod, "modRequirements");
        Object(requirements, "nexusRequirements");
        var collection = Field(requirements, "nexusRequirements");
        Object(collection, "nodes", "nodesCount", "totalCount");
        foreach (var node in Array(Field(collection, "nodes")))
            Object(node, "id", "gameId", "modId", "modName", "notes", "url", "externalRequirement");
    }

    private static NexusAdultContentClassification GraphModData(JsonElement mod, long modId, bool fileProbe = false)
    {
        Object(mod, fileProbe
            ? ["gameId", "modId", "adultContent", "game", "version", "legacyModRequirementsEnabled"]
            : ["gameId", "modId", "adultContent", "game", "version"]);
        if (Number(mod, "modId") != modId || Number(mod, "gameId") != GameId)
            throw Invalid();
        Game(mod);
        RequiredText(mod, "version");
        return Field(mod, "adultContent").ValueKind switch
        {
            JsonValueKind.False => NexusAdultContentClassification.NonAdult,
            JsonValueKind.True => NexusAdultContentClassification.Adult,
            JsonValueKind.Null => NexusAdultContentClassification.Unknown,
            _ => throw Invalid()
        };
    }

    internal static IReadOnlySet<long> GraphFiles(JsonElement root, long modId) =>
        GraphFileCategories(root, modId).Keys.ToHashSet();

    internal static IReadOnlyDictionary<long, string> GraphFileCategories(JsonElement root, long modId)
    {
        var ids = new Dictionary<long, string>();
        foreach (var file in Array(GraphTarget(root, "modFiles")))
        {
            Object(file, "game", "fileId", "modId", "version", "category", "categoryId", "name", "date", "size");
            Game(file);
            var id = Number(file, "fileId");
            var category = RequiredText(file, "category");
            if (Number(file, "modId") != modId || id <= 0 || !ids.TryAdd(id, category) ||
                Number(file, "categoryId") < 0 || Number(file, "date") < 0 || Number(file, "size") < 0 ||
                category is not ("MAIN" or "UPDATE" or "OPTIONAL" or "OLD_VERSION" or
                    "MISCELLANEOUS" or "REMOVED" or "ARCHIVED"))
                throw Invalid();
            RequiredText(file, "name");
            RequiredText(file, "version");
        }
        return ids;
    }

    private static JsonElement GraphTarget(JsonElement root, string name)
    {
        Object(root, "data", "extensions"); // Any GraphQL errors, including partial data, reject this operation.
        var data = Field(root, "data");
        Object(data, name);
        return Field(data, name);
    }

    internal static bool? GraphAdultPreference(JsonElement root)
    {
        var preferences = GraphTarget(root, "preferences");
        Object(preferences, "adult");
        return Field(preferences, "adult").ValueKind switch
        {
            JsonValueKind.False => false,
            JsonValueKind.True => true,
            JsonValueKind.Null => null,
            _ => throw Invalid()
        };
    }

    internal static NexusModMetadata ProtectedV3Mod(JsonElement root, long modId)
    {
        Object(root, "data");
        var mod = Field(root, "data");
        Object(mod);
        // V3 numbers here are decimal string identities, not opaque IDs or global Mod IDs.
        if (RequiredText(mod, "game_id") != GameId.ToString(CultureInfo.InvariantCulture) ||
            RequiredText(mod, "game_scoped_id") != modId.ToString(CultureInfo.InvariantCulture) ||
            !ValidOpaqueId(RequiredText(mod, "id")) ||
            Field(mod, "adult_content").ValueKind != JsonValueKind.True ||
            RequiredText(mod, "status") != "published")
            throw Invalid();

        var category = Field(mod, "category");
        var categoryName = "";
        if (category.ValueKind != JsonValueKind.Null)
        {
            Object(category);
            categoryName = RequiredText(category, "name");
        }
        // No description, previews, file projections, or alternate endpoint enrichment.
        return new NexusModMetadata(GameDomain, modId, RequiredText(mod, "name"),
            RequiredText(mod, "author"), categoryName, "", null, [], RequiredText(mod, "version"));
    }

    private static void Game(JsonElement parent)
    {
        var game = Field(parent, "game");
        Object(game, "id", "domainName");
        if (Number(game, "id") != GameId || RequiredText(game, "domainName") != GameDomain)
            throw Invalid();
    }

    internal static NexusModMetadata Mod(JsonElement root, long modId)
    {
        Object(root);
        if (Number(root, "mod_id") != modId || RequiredText(root, "domain_name") != GameDomain)
            throw Invalid();
        if (root.TryGetProperty("contains_adult_content", out var adult) && adult.ValueKind != JsonValueKind.False)
            throw new NexusApiReadException(adult.ValueKind == JsonValueKind.True
                ? NexusApiReadFailure.Restricted : NexusApiReadFailure.UnknownClassification);
        return new NexusModMetadata(GameDomain, modId, RequiredText(root, "name"),
            Text(root, "author") ?? "", Text(root, "category_name") ?? "", Text(root, "summary") ?? "",
            Timestamp(root, "updated_timestamp"), [], RequiredText(root, "version"));
    }

    internal static Uri FreeDownloadLink(JsonElement root)
    {
        Uri? preferred = null;
        var count = 0;
        foreach (var item in Array(root))
        {
            Object(item);
            if (++count > 32 || !Uri.TryCreate(RequiredText(item, "URI"), UriKind.Absolute, out var uri) ||
                !IsValidDownloadUri(uri))
                throw Invalid();
            preferred ??= uri;
        }
        return preferred ?? throw Invalid();
    }

    // The API authorizes these changing CDN locations. Never accept an IP literal,
    // credentials, plain HTTP or a provider API URL as an archive transport target.
    internal static bool IsValidDownloadUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && !uri.IsLoopback &&
        uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.Contains('.') &&
        !uri.IdnHost.EndsWith(".", StringComparison.Ordinal) &&
        !string.Equals(uri.IdnHost, "api.nexusmods.com", StringComparison.OrdinalIgnoreCase) &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal static IReadOnlyList<NexusFileInfo> Files(JsonElement root, long modId)
    {
        Object(root);
        VerifyOptionalRestIdentity(root, modId);
        var files = Array(Field(root, "files")).Select(file => File(file, modId)).ToArray();
        if (files.Select(file => file.FileId).Distinct().Count() != files.Length)
            throw Invalid();
        return files;
    }

    internal static NexusFileInfo File(JsonElement root, long modId, long? fileId = null)
    {
        Object(root);
        VerifyOptionalRestIdentity(root, modId);
        var returned = Number(root, "file_id");
        var name = RequiredText(root, "file_name");
        if (returned <= 0 || (fileId.HasValue && returned != fileId) ||
            name.Contains('/') || name.Contains('\\') || name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw Invalid();
        var size = OptionalNumber(root, "size_in_bytes") ?? 0;
        if (size < 0)
            throw Invalid();
        return new NexusFileInfo(returned, name, RequiredText(root, "name"),
            RequiredText(root, "version"), size, Timestamp(root, "uploaded_timestamp"));
    }

    private static void VerifyOptionalRestIdentity(JsonElement node, long modId)
    {
        // Some v1 file envelopes omit parent fields. They are scoped by the requested path.
        if ((node.TryGetProperty("mod_id", out _) && Number(node, "mod_id") != modId) ||
            (node.TryGetProperty("domain_name", out _) && RequiredText(node, "domain_name") != GameDomain))
            throw Invalid();
    }

    internal static NexusUpdateFileVersion ScopedVersion(JsonElement root, long id)
    {
        Object(root);
        var version = Version(Field(root, "data"));
        return version.NumericFileId == id ? version : throw Invalid();
    }

    internal static (NexusUpdateFileVersion Version, string? ActiveCategory) ScopedUpdateVersion(JsonElement root, long id)
    {
        var version = ScopedVersion(root, id);
        var category = Text(Field(root, "data"), "category");
        return (version, category is "main" or "update" or "optional" or "miscellaneous" ? category : null);
    }

    internal static string ExactOrdinaryModIdentity(JsonElement root, long modId)
    {
        Object(root, "data");
        var mod = Field(root, "data");
        Object(mod);
        if (Number(mod, "game_id") != GameId || Number(mod, "game_scoped_id") != modId ||
            Field(mod, "adult_content").ValueKind != JsonValueKind.False ||
            RequiredText(mod, "status") != "published" || !ValidOpaqueId(RequiredText(mod, "id")))
            throw Invalid();
        return RequiredText(mod, "id");
    }

    internal static IReadOnlyList<NexusUpdateFileVersion> Versions(JsonElement root, string parent)
    {
        Object(root);
        var data = Field(root, "data");
        Object(data);
        var versions = Array(Field(data, "versions")).Select(Version).ToArray();
        RequireComplete(root, versions.Length);
        RequireComplete(data, versions.Length);
        if (versions.Length == 0 || versions.Any(v => v.ModFileUuid != parent) ||
            versions.Select(v => v.NumericFileId).Distinct().Count() != versions.Length ||
            versions.Select(v => v.VersionUuid).Distinct(StringComparer.OrdinalIgnoreCase).Count() != versions.Length)
            throw Invalid();
        return versions;
    }

    internal static void RequireComplete(JsonElement node, int length)
    {
        if ((node.TryGetProperty("partial", out var partial) && partial.ValueKind != JsonValueKind.False) ||
            (node.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null) ||
            (node.TryGetProperty("pagination", out var pagination) && pagination.ValueKind != JsonValueKind.Null) ||
            (node.TryGetProperty("has_next_page", out var more) && more.ValueKind != JsonValueKind.False) ||
            (node.TryGetProperty("total_count", out _) && Number(node, "total_count") != length))
            throw Invalid();
        foreach (string envelope in new[] { "links", "meta" })
        {
            if (node.TryGetProperty(envelope, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                Object(value);
                if (value.TryGetProperty("links", out _) || value.TryGetProperty("meta", out _))
                    throw Invalid();
                RequireComplete(value, length);
            }
        }
    }

    private static NexusUpdateFileVersion Version(JsonElement root)
    {
        Object(root);
        var file = Field(root, "file");
        Object(file);
        var id = Number(root, "game_scoped_id");
        var version = RequiredText(root, "id");
        var parent = RequiredText(file, "id");
        var position = Field(root, "position");
        if (id <= 0 || !ValidOpaqueId(version) || !ValidOpaqueId(parent) ||
            !decimal.TryParse(position.ValueKind == JsonValueKind.String ? position.GetString() :
                position.ValueKind == JsonValueKind.Number ? position.GetRawText() : null,
                NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rank))
            throw Invalid();
        DateTimeOffset? uploadedAt = null;
        if (Text(root, "uploaded_at") is { } uploaded)
        {
            if (!DateTimeOffset.TryParse(uploaded, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
                    out var timestamp))
                throw Invalid();
            uploadedAt = timestamp;
        }
        return new NexusUpdateFileVersion(id, version, parent, Text(root, "name") ?? "",
            RequiredText(root, "version"), rank, uploadedAt);
    }

    private static void Object(JsonElement value, params string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (value.EnumerateObject().Any(field => !names.Add(field.Name) ||
            (allowed.Length != 0 && !allowed.Contains(field.Name, StringComparer.Ordinal))))
            throw Invalid();
    }

    private static JsonElement.ArrayEnumerator Array(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw Invalid();

    private static JsonElement Field(JsonElement value, string key) =>
        value.TryGetProperty(key, out var field) ? field : throw Invalid();

    private static string RequiredText(JsonElement value, string key) =>
        Text(value, key) is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl)
            ? text : throw Invalid();

    private static string? Text(JsonElement value, string key) =>
        !value.TryGetProperty(key, out var field) || field.ValueKind == JsonValueKind.Null ? null :
            field.ValueKind == JsonValueKind.String && field.GetString() is { Length: <= 65536 } text ? text :
            throw Invalid();

    private static long Number(JsonElement value, string key) =>
        OptionalNumber(value, key) ?? throw Invalid();

    private static long? OptionalNumber(JsonElement value, string key)
    {
        if (!value.TryGetProperty(key, out var field) || field.ValueKind == JsonValueKind.Null)
            return null;
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number))
            return number;
        if (field.ValueKind == JsonValueKind.String &&
            long.TryParse(field.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out number))
            return number;
        throw Invalid();
    }

    private static DateTimeOffset? Timestamp(JsonElement value, string field) =>
        OptionalNumber(value, field) switch
        {
            null or 0 => null,
            > 0 and <= 253402300799L and { } time => DateTimeOffset.FromUnixTimeSeconds(time),
            _ => throw Invalid()
        };
}

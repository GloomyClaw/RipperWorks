using System.Globalization;
using System.Text.Json;
using RipperWorks.Core;
using static RipperWorks.Downloader.NexusAuthorizedReadTransport;

namespace RipperWorks.Downloader;

internal static class NexusProtectedFileResponse
{
    internal sealed record VersionDetails(NexusUpdateFileVersion Identity, bool Managers, string Category,
        string Scan, long Size);

    internal static VersionDetails ReadScoped(JsonElement root, long numeric)
    {
        var data = Field(root, "data");
        return new(NexusReadResponse.ScopedVersion(root, numeric), Field(data, "supports_mod_managers").GetBoolean(),
            Text(data, "category"), Text(data, "security_scan_status"), ReadNumber(data, "size_in_bytes"));
    }

    internal static IReadOnlyDictionary<string, int> ReadActiveParents(JsonElement root)
    {
        var data = Field(root, "data");
        var files = Field(data, "mod_files");
        var count = files.GetArrayLength();
        NexusReadResponse.RequireComplete(root, count);
        NexusReadResponse.RequireComplete(data, count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var active = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in files.EnumerateArray())
        {
            var id = Opaque(file, "id");
            if (!seen.Add(id))
                throw Invalid();
            if (Field(file, "is_active").GetBoolean())
            {
                var versions = ReadNumber(file, "versions_count");
                if (versions > int.MaxValue)
                    throw Invalid();
                active.Add(id, (int)versions);
            }
        }
        return active;
    }

    internal static HashSet<NexusModIdentity> ReadDependencyTargets(JsonElement root, long source)
    {
        var definitions = Field(root, "dependency_definitions");
        NexusReadResponse.RequireComplete(root, definitions.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var seenRanges = new HashSet<string>(StringComparer.Ordinal);
        var targets = new HashSet<NexusModIdentity>();
        foreach (var definition in definitions.EnumerateArray())
        {
            if (!seen.Add(Opaque(definition, "id")))
                throw Invalid();
            var ranges = Field(definition, "ranges");
            if (ranges.GetArrayLength() == 0)
                throw Invalid();
            foreach (var range in ranges.EnumerateArray())
            {
                if (!seenRanges.Add(Opaque(range, "id")))
                    throw Invalid();
                var file = Field(range, "target_mod_file");
                var fileId = Opaque(file, "id");
                ExpectVersionParent(Field(range, "min_version"), fileId);
                var max = Field(range, "max_version");
                if (max.ValueKind != JsonValueKind.Null)
                    ExpectVersionParent(max, fileId);
                var mod = Field(file, "mod");
                var game = Field(mod, "game");
                var gameId = ReadNumber(game, "id");
                var modId = ReadNumber(mod, "game_scoped_id");
                var domain = Text(game, "domain_name");
                if (gameId == GameId && (domain != GameDomain || modId == source) || gameId != GameId && domain == GameDomain)
                    throw Invalid();
                targets.Add(new(gameId, modId));
            }
        }
        return targets;
    }

    private static void ExpectVersionParent(JsonElement version, string parent)
    {
        _ = Opaque(version, "id");
        if (Opaque(Field(version, "file"), "id") != parent)
            throw Invalid();
    }

    internal static bool IsArchiveBasename(string name)
    {
        if (name.Length > 255 || name != name.Trim() || name.EndsWith('.') ||
            Path.GetExtension(name).ToLowerInvariant() is not (".zip" or ".7z" or ".rar"))
            return false;
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem.Length != 0 && stem is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]));
    }

    internal static JsonElement Field(JsonElement value, string key)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (value.EnumerateObject().Any(property => !names.Add(property.Name)) || !value.TryGetProperty(key, out var field))
            throw Invalid();
        return field;
    }

    internal static string Text(JsonElement value, string key) =>
        Field(value, key).GetString() is { Length: > 0 } text && !text.Any(char.IsControl) ? text : throw Invalid();

    internal static string Opaque(JsonElement value, string key) =>
        Text(value, key) is { } text && ValidOpaqueId(text) ? text : throw Invalid();

    internal static long ReadNumber(JsonElement value, string key)
    {
        var field = Field(value, key);
        var raw = field.ValueKind == JsonValueKind.Number ? field.GetRawText() : field.GetString();
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number : throw Invalid();
    }
}

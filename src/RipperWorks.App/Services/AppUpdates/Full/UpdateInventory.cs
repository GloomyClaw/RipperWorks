using System.Collections.Frozen;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed record UpdateFile(string Path, long Size, string Sha256);

internal static class UpdateInventory
{
    internal const int MaximumFiles = 4096;
    internal const long MaximumExpandedBytes = 1024L * 1024 * 1024;

    internal static IReadOnlyDictionary<string, UpdateFile> Parse(JsonElement table)
    {
        if (table.ValueKind != JsonValueKind.Array || table.GetArrayLength() is 0 or > MaximumFiles)
            throw new InvalidDataException("UpdateInventoryCount");
        var files = new Dictionary<string, UpdateFile>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var item in table.EnumerateArray())
        {
            var file = SignedUpdateManifest.Fields(item, "path", "size", "sha256");
            var name = RequirePackageName(SignedUpdateManifest.String(file, "path"));
            var size = SignedUpdateManifest.Number(file, "size", 0, GitHubRelease.MaximumArchiveSize);
            var hash = SignedUpdateManifest.Hash(file, "sha256");
            total += size;
            if (total > MaximumExpandedBytes || !names.Add(name))
                throw new InvalidDataException("UpdateInventoryLimitOrDuplicate");
            files.Add(name, new UpdateFile(name, size, hash));
        }

        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Keys)
        {
            for (var split = file.LastIndexOf('/'); split >= 0; split = file.LastIndexOf('/', split - 1))
            {
                var folder = file[..split];
                if (names.Contains(folder) || directories.TryGetValue(folder, out var spelling) && spelling != folder)
                    throw new InvalidDataException("UpdateInventoryPathCollision");
                directories.TryAdd(folder, folder);
            }
        }
        if (!files.ContainsKey("RipperWorks.exe") || !files.ContainsKey("app/RipperWorks.dll") ||
            !files.ContainsKey("licenses/THIRD-PARTY-NOTICES.md"))
            throw new InvalidDataException("UpdateLayoutIncomplete");
        return files.ToFrozenDictionary(StringComparer.Ordinal);
    }

    internal static string RequirePackageName(string path)
    {
        if (path.Length is 0 or > 220 || !(path == "RipperWorks.exe" ||
            path.StartsWith("app/", StringComparison.Ordinal) || path.StartsWith("licenses/", StringComparison.Ordinal)))
            throw new InvalidDataException("UpdateLayoutPath");
        var components = path.Split('/');
        if (components.Length > 10)
            throw new InvalidDataException("UpdatePathDepth");
        foreach (var item in components)
        {
            if (item.Length is 0 or > 100 || item[0] is ' ' or '.' || item[^1] is ' ' or '.' ||
                !item.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' '))
                throw new InvalidDataException("UpdatePathCharacter");
            var baseName = item.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (baseName is "CON" or "PRN" or "AUX" or "NUL" || baseName.Length == 4 &&
                (baseName.StartsWith("COM", StringComparison.Ordinal) || baseName.StartsWith("LPT", StringComparison.Ordinal)) &&
                char.IsAsciiDigit(baseName[^1]))
                throw new InvalidDataException("UpdateDeviceName");
        }
        return path;
    }

    internal static async Task VerifyTreeAsync(string root, IReadOnlyDictionary<string, UpdateFile> inventory, CancellationToken ct)
    {
        UpdateLocalPath.Require(root);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var expectedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in inventory.Keys)
        {
            for (var split = entry.LastIndexOf('/'); split >= 0; split = entry.LastIndexOf('/', split - 1))
                expectedDirectories.Add(entry[..split]);
        }
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(UpdateLocalPath.Require(folder)))
            {
                ct.ThrowIfCancellationRequested();
                UpdateLocalPath.Require(path);
                var name = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (Directory.Exists(path))
                {
                    if (!expectedDirectories.Contains(name))
                        throw new InvalidDataException("UpdateUnexpectedDirectory");
                    pending.Push(path);
                    continue;
                }
                if (!inventory.TryGetValue(name, out var item) || !seen.Add(name))
                    throw new InvalidDataException("UpdateUnexpectedFile");
                await using var stream = File.OpenRead(path);
                if (stream.Length != item.Size ||
                    Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)) != item.Sha256)
                    throw new InvalidDataException("UpdateFileDigest");
            }
        }
        if (seen.Count != inventory.Count)
            throw new InvalidDataException("UpdateInventoryMissingFile");
    }
}

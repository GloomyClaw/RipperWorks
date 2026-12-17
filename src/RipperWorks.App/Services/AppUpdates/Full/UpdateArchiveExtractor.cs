using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace RipperWorks.App.Services.AppUpdates;

internal static class UpdateArchiveExtractor
{
    internal static async Task ExtractAsync(string archivePath, string target, IReadOnlyDictionary<string, UpdateFile> expected,
        CancellationToken ct)
    {
        UpdateLocalPath.Require(target);
        if (Directory.Exists(target) || File.Exists(target))
            throw new InvalidDataException("UpdateExtractionRootAlreadyExists");
        using var archive = ZipFile.OpenRead(UpdateLocalPath.Require(archivePath));
        if (archive.Entries.Count != expected.Count)
            throw new InvalidDataException("UpdateArchiveInventoryCount");
        var paths = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            const string prefix = "RipperWorks/";
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("UpdateArchiveRoot");
            var path = UpdateInventory.RequirePackageName(entry.FullName[prefix.Length..]);
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType is not (0 or 0x8000) || (entry.ExternalAttributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                !expected.TryGetValue(path, out var file) || entry.Length != file.Size ||
                (entry.Length > 0 && (entry.CompressedLength <= 0 || entry.Length > 500 * entry.CompressedLength)) ||
                !paths.TryAdd(path, entry))
                throw new InvalidDataException("UpdateArchiveEntry");
        }

        Directory.CreateDirectory(target);
        foreach (var (name, entry) in paths)
        {
            ct.ThrowIfCancellationRequested();
            var path = UpdateLocalPath.Require(Path.Combine(target, name.Replace('/', '\\')));
            if (!UpdateLocalPath.Contains(target, path))
                throw new InvalidDataException("UpdateArchiveEscaped");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await ExtractOneAsync(entry, UpdateLocalPath.Require(path), expected[name], ct).ConfigureAwait(false);
        }
        await UpdateInventory.VerifyTreeAsync(target, expected, ct).ConfigureAwait(false);
    }

    private static async Task ExtractOneAsync(ZipArchiveEntry entry, string path, UpdateFile expected, CancellationToken ct)
    {
        await using var input = entry.Open();
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var length = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (length == 0)
                break;
            total += length;
            if (total > expected.Size)
                throw new InvalidDataException("UpdateArchiveExpansion");
            digest.AppendData(buffer.AsSpan(0, length));
            await output.WriteAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
        }
        if (total != expected.Size || Convert.ToHexString(digest.GetHashAndReset()) != expected.Sha256)
            throw new InvalidDataException("UpdateArchiveFileDigest");
        await output.FlushAsync(ct).ConfigureAwait(false);
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed class UpdateSpaceException() : IOException("UpdateSpace");

internal sealed record StagedAppUpdate(string Transaction, string Tree, SignedUpdateManifest Manifest);

internal sealed class AppUpdateStager(string root, GitHubUpdateAssetFetcher fetcher, TimeProvider clock,
    byte[] pinnedKey, Func<string, long>? freeSpace = null)
{
    internal async Task<StagedAppUpdate?> FindPreparedAsync(Version installed, CancellationToken token)
    {
        UpdateLocalPath.Require(root);
        if (!Directory.Exists(root) || !File.Exists(Path.Combine(root, "verified-release.json")))
            return null;
        using var gate = new FileStream(UpdateLocalPath.Require(Path.Combine(root, "staging.lock")),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var known = UpdateDisk.Read<HighWater>(Path.Combine(root, "verified-release.json"));
        foreach (var transaction in Directory.EnumerateDirectories(root, "release-*").Take(4))
        {
            if (!Guid.TryParseExact(Path.GetFileName(transaction)["release-".Length..], "N", out _) ||
                File.Exists(Path.Combine(transaction, "archive.part")))
                continue;
            try
            {
                var bytes = await UpdateDisk.ReadAsync(Path.Combine(transaction, "signed.json"),
                    SignedUpdateManifest.MaximumBytes, token).ConfigureAwait(false);
                if (Convert.ToHexString(SHA256.HashData(bytes)) != known.Fingerprint)
                    continue;
                var signature = await UpdateDisk.ReadAsync(Path.Combine(transaction, "signature.bin"), 64, token).ConfigureAwait(false);
                var manifest = SignedUpdateManifest.Verify(bytes, signature, pinnedKey, installed, clock.GetUtcNow());
                var tree = UpdateLocalPath.Require(Path.Combine(transaction, "tree"));
                if (manifest.Sequence == known.Sequence && Directory.Exists(tree))
                    return new(transaction, tree, manifest);
            }
            catch (Exception ex) when (AppUpdatePreferencesStore.IsFileError(ex) || ex is CryptographicException or JsonException)
            {
                // A partial, expired, or invalid transaction is never proposed for application.
            }
        }
        return null;
    }

    internal async Task<StagedAppUpdate> PrepareAsync(GitHubRelease release, Version installed, IProgress<int>? progress,
        CancellationToken token)
    {
        if (release.Package is not { } archive || release.Manifest is not { } manifest || release.Signature is not { } signature ||
            release.Version <= installed || signature.Size != 64)
            throw new InvalidDataException("UpdateMissingSignedAssets");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(8));
        token = lifetime.Token;
        var payload = await fetcher.ReadAsync(manifest, SignedUpdateManifest.MaximumBytes, token).ConfigureAwait(false);
        var signed = await fetcher.ReadAsync(signature, 64, token).ConfigureAwait(false);
        var verified = SignedUpdateManifest.Verify(payload, signed, pinnedKey, installed, clock.GetUtcNow());
        verified.RequireSelection(release, payload, signed, clock.GetUtcNow());

        UpdateLocalPath.Require(root);
        Directory.CreateDirectory(root);
        await using var gate = new FileStream(UpdateLocalPath.Require(Path.Combine(root, "staging.lock")),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var fingerprint = Convert.ToHexString(SHA256.HashData(payload));
        var water = UpdateLocalPath.Require(Path.Combine(root, "verified-release.json"));
        var known = RequireFresh(water, verified.Sequence, fingerprint);
        var prepared = await StagingRetention.MaintainAsync(root, pinnedKey, clock, installed, known, fingerprint, token).ConfigureAwait(false);
        if (prepared is not null)
            return prepared;
        if (Directory.EnumerateDirectories(root, "release-*").Take(3).Count() >= 3)
            throw new UpdateTransactionLimitException();
        var expanded = verified.Files.Values.Sum(file => file.Size);
        // Space for transfer, expanded bytes, a possible helper/runtime copy and journal headroom.
        var requiredSpace = verified.ArchiveSize + 2 * expanded + 128L * 1024 * 1024;
        if ((freeSpace?.Invoke(root) ?? new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace) < requiredSpace)
            throw new UpdateSpaceException();

        var transaction = UpdateLocalPath.Require(Path.Combine(root, $"release-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(transaction);
        var zip = Path.Combine(transaction, "archive.part");
        var tree = Path.Combine(transaction, "tree");
        var complete = false;
        try
        {
            await fetcher.DownloadAsync(archive, zip, verified.ArchiveSha256, progress, token).ConfigureAwait(false);
            await UpdateArchiveExtractor.ExtractAsync(zip, tree, verified.Files, token).ConfigureAwait(false);
            await WriteNewAsync(Path.Combine(transaction, "signed.json"), payload, token).ConfigureAwait(false);
            await WriteNewAsync(Path.Combine(transaction, "signature.bin"), signed, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Delete(UpdateLocalPath.Require(zip));
            UpdateDisk.Record(water, new HighWater(verified.Sequence, fingerprint), overwrite: true);
            complete = true;
            return new(transaction, tree, verified);
        }
        finally
        {
            if (!complete)
                TryRemoveIncomplete(transaction, verified.Files.Keys);
        }
    }

    private static HighWater? RequireFresh(string path, long sequence, string fingerprint)
    {
        if (!File.Exists(path))
            return null;
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > 4096)
            throw new InvalidDataException("UpdateHighWaterFormat");
        var known = JsonSerializer.Deserialize<HighWater>(stream);
        if (known is null || known.Sequence <= 0 || known.Fingerprint?.Length != 64 || known.Sequence > sequence ||
            known.Sequence == sequence && known.Fingerprint != fingerprint)
            throw new InvalidDataException("UpdateReplay");
        return known;
    }

    private static async Task WriteNewAsync(string path, byte[] bytes, CancellationToken ct)
    {
        await using var stream = new FileStream(UpdateLocalPath.Require(path), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void TryRemoveIncomplete(string directory, IEnumerable<string> plannedFiles)
    {
        try
        {
            // Only the current failed transfer and only its exact created destinations.
            var files = plannedFiles.Select(path => "tree/" + path).Append("archive.part")
                .Append("signed.json").Append("signature.bin").ToHashSet(StringComparer.Ordinal);
            var known = UpdateRetention.Ancestors(files);
            var pending = new Stack<string>();
            var actualFiles = new List<string>();
            var actualDirectories = new List<string>();
            pending.Push(UpdateLocalPath.Require(directory));
            while (pending.TryPop(out var folder))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    UpdateLocalPath.Require(entry);
                    var name = Path.GetRelativePath(directory, entry).Replace('\\', '/');
                    if (Directory.Exists(entry) && known.Contains(name))
                    {
                        actualDirectories.Add(entry);
                        pending.Push(entry);
                    }
                    else if (File.Exists(entry) && files.Contains(name))
                        actualFiles.Add(entry);
                    else
                        return;
                }
            }
            foreach (var path in actualFiles) File.Delete(UpdateLocalPath.Require(path));
            foreach (var path in actualDirectories.OrderByDescending(path => path.Length))
                Directory.Delete(UpdateLocalPath.Require(path));
            Directory.Delete(UpdateLocalPath.Require(directory), recursive: false);
        }
        catch (Exception ex) when (AppUpdatePreferencesStore.IsFileError(ex))
        {
            // Inert incomplete storage is retained on a cleanup failure.
        }
    }

    internal sealed record HighWater(long Sequence, string Fingerprint);
}

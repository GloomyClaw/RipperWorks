using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RipperWorks.App.Services;

internal sealed partial class LanguagePackageStore
{
    private sealed record OfficialInstallProof(string Digest, LanguagePackage? ConsentedPrevious);

#if RW_LANGUAGES_ONLINE
    // The existing owner validates and publishes the very same bytes read from the
    // exclusive staging handle; a digest check on a path followed by reopening is not sufficient.
    internal async Task<LanguagePackage> InstallVerifiedAsync(Stream stagedFile, OfficialLanguages.OfficialLanguageEntry entry,
        IReadOnlyList<LanguagePackage> current, LanguagePackage? consentedPrevious, CancellationToken token)
    {
        if (stagedFile.Length != entry.Size || entry.Size is <= 0 or > LanguagePackageParser.MaximumBytes)
            throw new OfficialLanguages.OfficialLanguageException(OfficialLanguages.OfficialLanguageIssue.BadPackage);
        stagedFile.Position = 0;
        var bytes = new byte[entry.Size];
        await stagedFile.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (Digest(bytes) != entry.Digest)
            throw new OfficialLanguages.OfficialLanguageException(OfficialLanguages.OfficialLanguageIssue.BadPackage);
        var package = LanguagePackageParser.Parse(bytes, applicationVersion, english);
        entry.MatchPackage(package);
        return await CommitAsync(bytes, package, current, new(entry.Digest, consentedPrevious), token).ConfigureAwait(false);
    }
#endif

    private async Task VerifyPriorDestinationAsync(string destination, LanguagePackage? previous,
        OfficialInstallProof official, CancellationToken token)
    {
        if (!ReferenceEquals(previous, official.ConsentedPrevious) || File.Exists(destination) != (previous is not null))
            throw new LanguagePackageException(LanguagePackageIssue.OfficialConflict);
        if (previous is null) return;
        var (bytes, installed) = await ReadPackageAsync(destination, token).ConfigureAwait(false);
        installed = DiscoverOrigin(installed, bytes);
        if (!SameInstalledPackage(previous, installed))
            throw new LanguagePackageException(LanguagePackageIssue.OfficialConflict);
    }

    private static bool SameInstalledPackage(LanguagePackage left, LanguagePackage right) =>
        left.LanguageId == right.LanguageId && left.PackageVersion == right.PackageVersion &&
        left.ContentDigest is not null && left.ContentDigest == right.ContentDigest && left.OfficialDigest == right.OfficialDigest;

    private LanguagePackage DiscoverOrigin(LanguagePackage package, byte[] bytes)
    {
        var sha = Digest(bytes);
        try
        {
            var hashes = ReadOrigin(OriginPath(package.LanguageId));
            if (hashes.Contains(sha, StringComparer.Ordinal)) return package with { ContentDigest = sha, OfficialDigest = sha };
        }
        catch (Exception ex) when (IsFileRejection(ex)) { /* A missing/broken receipt never grants provenance. */ }
        return package with { ContentDigest = sha };
    }

    private void PrepareOrigin(LanguagePackage incoming, byte[] bytes, LanguagePackage? previous, OfficialInstallProof? official)
    {
        var path = OriginPath(incoming.LanguageId);
        var hashes = ReadOrigin(path);
        if (official is null)
        {
            // A manually imported byte-identical copy is local, including after uninstall/crash.
            if (!hashes.Contains(Digest(bytes), StringComparer.Ordinal)) return;
            WriteOrigin(path, previous?.OfficialDigest, null);
            return;
        }
        WriteOrigin(path, previous?.OfficialDigest, official.Digest);
    }

    private static string[] ReadOrigin(string path)
    {
        RequireSafeLocalPath(path);
        if (!File.Exists(path)) return [];
        using var stream = File.OpenRead(path);
        if (stream.Length is not (0 or 65 or 130)) return [];
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        var lines = Encoding.ASCII.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines.All(IsDigest) ? lines : [];
    }

    private static void WriteOrigin(string path, string? previous, string? next)
    {
        // Both prior and pending hashes are authorized before the package rename. If
        // interrupted, whichever exact tree is live keeps its correct provenance.
        var pending = Path.Combine(Path.GetDirectoryName(path)!, ".official-origin.tmp");
        RequireSafeLocalPath(pending);
        bool owned = false;
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                owned = true;
                foreach (var digest in new[] { previous, next }.Distinct(StringComparer.Ordinal))
                    if (digest is not null) stream.Write(Encoding.ASCII.GetBytes(digest + "\n"));
                stream.Flush(flushToDisk: true);
            }
            RequireSafeLocalPath(path);
            File.Move(pending, path, overwrite: true);
            owned = false;
        }
        finally { if (owned) TryDeleteOwnedTemporary(pending); }
    }

    internal static void TryDeleteOwnedTemporary(string path)
    {
        try { RequireSafeLocalPath(path); File.Delete(path); }
        catch (Exception ex) when (IsFileRejection(ex)) { /* Preserve an ambiguous or locked staging file. */ }
    }

    private string OriginPath(string id) => Path.ChangeExtension(OwnedPath(id), ".official-origin");
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool IsDigest(string value) => value.Length == 64 && value.All(ch => ch is >= '0' and <= '9' or >= 'A' and <= 'F');
}

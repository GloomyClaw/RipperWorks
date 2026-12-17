using System.IO;
using RipperWorks.Core;

namespace RipperWorks.App.Services;

/// <summary>Single local file owner. Calls are serialized by the Settings package workflow.</summary>
internal sealed partial class LanguagePackageStore(
    string packagesDirectory,
    Version? applicationVersion,
    IReadOnlyDictionary<string, string> english)
{
    internal const int MaximumPackages = 32;
    private readonly string _directory = Path.GetFullPath(packagesDirectory);
    private readonly SemaphoreSlim _mutations = new(1, 1);

    // Path validation and directory enumeration are synchronous; callers await the entire scan.
    public Task<IReadOnlyList<LanguagePackage>> DiscoverAsync(CancellationToken cancellationToken) =>
        Task.Run(() => DiscoverCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<LanguagePackage>> DiscoverCoreAsync(CancellationToken cancellationToken)
    {
        var packages = new List<LanguagePackage>();
        try
        {
            RequireSafeLocalPath(_directory);
            if (!Directory.Exists(_directory))
                return packages.AsReadOnly();
            foreach (var file in Directory.EnumerateFiles(_directory, "lang-*.json").Take(MaximumPackages * 4))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var (bytes, package) = await ReadPackageAsync(file, cancellationToken).ConfigureAwait(false);
                    if (Path.GetFileName(file).Equals(FileName(package.LanguageId), StringComparison.OrdinalIgnoreCase) &&
                        packages.All(item => item.LanguageId != package.LanguageId))
                        packages.Add(DiscoverOrigin(package, bytes));
                    if (packages.Count == MaximumPackages)
                        break;
                }
                catch (Exception ex) when (IsFileRejection(ex))
                {
                    // A broken or inaccessible package cannot disable other languages or startup.
                }
            }
        }
        catch (Exception ex) when (IsFileRejection(ex))
        {
            // An inaccessible/redirected store is treated as unavailable until a user operation.
        }
        return packages.AsReadOnly();
    }

    public async Task<LanguagePackage> InstallAsync(string source, IReadOnlyList<LanguagePackage> current,
        CancellationToken cancellationToken)
    {
        var (bytes, package) = await ReadPackageAsync(source, cancellationToken).ConfigureAwait(false);
        return await CommitAsync(bytes, package, current, expectedOfficial: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<LanguagePackage> CommitAsync(byte[] bytes, LanguagePackage package, IReadOnlyList<LanguagePackage> current,
        OfficialInstallProof? expectedOfficial, CancellationToken cancellationToken)
    {
        if (!await _mutations.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new LanguagePackageException(LanguagePackageIssue.StorageError);
        try { return await PublishAsync(bytes, package, current, expectedOfficial, cancellationToken).ConfigureAwait(false); }
        finally { _mutations.Release(); }
    }

    private async Task<LanguagePackage> PublishAsync(byte[] bytes, LanguagePackage package, IReadOnlyList<LanguagePackage> current,
        OfficialInstallProof? official, CancellationToken cancellationToken)
    {
        var previous = current.FirstOrDefault(item => item.LanguageId == package.LanguageId);
        if (previous is null && current.Count >= MaximumPackages)
            throw new LanguagePackageException(LanguagePackageIssue.Limits);
        if (previous is not null && package.PackageVersion <= previous.PackageVersion)
            throw new LanguagePackageException(LanguagePackageIssue.OlderVersion);

        var destination = OwnedPath(package.LanguageId);
        RequireSafeLocalPath(destination);
        if (official is not null)
            await VerifyPriorDestinationAsync(destination, previous, official, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(_directory);
        RequireSafeLocalPath(destination);
        var temporary = Path.Combine(_directory, official is null ? $".language-{Guid.NewGuid():N}.tmp" : ".official-install.tmp");
        RequireSafeLocalPath(temporary);
        var ownsTemporary = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                ownsTemporary = true;
                await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            RequireSafeLocalPath(temporary);
            RequireSafeLocalPath(destination);
            PrepareOrigin(package, bytes, previous, official);
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(destination))
                File.Replace(temporary, destination, destinationBackupFileName: null);
            else
                File.Move(temporary, destination);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try
                {
                    RequireSafeLocalPath(temporary);
                    File.Delete(temporary);
                }
                catch (Exception ex) when (IsFileRejection(ex))
                {
                    // A failed cleanup leaves an inert .tmp file, never a discoverable package.
                }
            }
        }
        return package with { ContentDigest = Digest(bytes), OfficialDigest = official?.Digest };
    }

    public void Remove(string id)
    {
        if (!_mutations.Wait(0))
            throw new LanguagePackageException(LanguagePackageIssue.StorageError);
        try
        {
            var path = OwnedPath(id);
            RequireSafeLocalPath(path);
            if (Directory.Exists(_directory))
                File.Delete(path); // Also reconcile an installed package removed since discovery.
        }
        finally { _mutations.Release(); }
    }

    private async Task<(byte[] Bytes, LanguagePackage Package)> ReadPackageAsync(string file, CancellationToken token)
    {
        RequireSafeLocalPath(file);
        if (!string.Equals(Path.GetExtension(file), ".json", StringComparison.OrdinalIgnoreCase))
            throw new LanguagePackageException(LanguagePackageIssue.InvalidMetadata);
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
            FileShare.Read, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > LanguagePackageParser.MaximumBytes)
            throw new LanguagePackageException(LanguagePackageIssue.Limits);
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        // A shared reader must not silently accept a changed/truncated stream.
        if (stream.ReadByte() != -1)
            throw new LanguagePackageException(LanguagePackageIssue.Limits);
        token.ThrowIfCancellationRequested();
        return (bytes, LanguagePackageParser.Parse(bytes, applicationVersion, english));
    }

    private string OwnedPath(string id)
    {
        if (SupportedLanguages.Normalize(id) != id || SupportedLanguages.IsBuiltIn(id))
            throw new LanguagePackageException(LanguagePackageIssue.UnsafePath);
        return Path.Combine(_directory, FileName(id));
    }

    private static string FileName(string id) => $"lang-{id}.json";

    internal static void RequireSafeLocalPath(string path)
    {
        // Only ordinary local drive paths. Device paths, ADS, UNC and mapped shares are not supported.
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':') ||
            path != Path.GetFullPath(path) || new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new LanguagePackageException(LanguagePackageIssue.UnsafePath);

        // Check the ancestors before touching the leaf. An attribute lookup on a
        // descendant would otherwise traverse a junction before we rejected it.
        var chain = new Stack<string>();
        for (string? segment = path; segment is not null; segment = Path.GetDirectoryName(segment))
            chain.Push(segment);
        foreach (var segment in chain)
        {
            try
            {
                if ((File.GetAttributes(segment) & FileAttributes.ReparsePoint) != 0)
                    throw new LanguagePackageException(LanguagePackageIssue.UnsafePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // A missing component has no descendants. Check again after creating the directory.
                return;
            }
        }
    }

    internal static bool IsFileRejection(Exception ex) =>
        ex is LanguagePackageException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}

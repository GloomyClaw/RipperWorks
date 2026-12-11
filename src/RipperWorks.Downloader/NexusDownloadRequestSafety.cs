using RipperWorks.Core;

namespace RipperWorks.Downloader;

// Session-bound download URLs are not queue recovery data. The queue/publisher still own the transfer.
internal static class NexusDownloadRequestSafety
{
    internal const string NewLinkMessage = "Request a fresh Nexus download link to continue.";

    internal static bool RequiresMemoryOnly(DownloaderEntry entry, Uri uri) =>
        entry.Source == DownloaderSource.Nexus &&
        (uri.Query.Length != 0 || uri.UserInfo.Length != 0 ||
            uri.Scheme.Equals("nxm", StringComparison.OrdinalIgnoreCase));

    internal static Exception SafeFailure(DownloaderDownloadRecord record, Exception failure) =>
        record.SourceUrl.Length != 0 ? failure :
        failure is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or
            System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Gone }
            ? new IOException(NewLinkMessage) : new IOException("The temporary Nexus download failed.");

    internal static async Task<bool> RequireFreshLinkOnRestoreAsync(IDownloaderRepository repository,
        DownloaderEntry entry, DownloaderDownloadRecord record, string temporaryRoot, Action cleanupDeferred, CancellationToken ct)
    {
        if (record.Status == DownloaderStatus.Canceled ||
            (record.SourceUrl.Length == 0 && entry.Status == DownloaderStatus.Canceled))
        {
            if (record.SourceUrl.Length == 0)
            {
                await repository.EnsureNoPendingPublicationAsync(entry.Id, ct).ConfigureAwait(false);
                DiscardOwnedPart(record, temporaryRoot, cleanupDeferred);
                if (record.Status != DownloaderStatus.Canceled)
                    await repository.SaveDownloadAsync(record with { Status = DownloaderStatus.Canceled }, ct)
                        .ConfigureAwait(false);
                if (entry.Status != DownloaderStatus.Canceled)
                {
                    entry.Status = DownloaderStatus.Canceled;
                    await repository.SaveEntryAsync(entry, ct).ConfigureAwait(false);
                }
            }
            return true;
        }
        if (record.SourceUrl.Length != 0 && (!Uri.TryCreate(record.SourceUrl, UriKind.Absolute, out var uri) ||
            !RequiresMemoryOnly(entry, uri)))
            return false;

        await repository.EnsureNoPendingPublicationAsync(entry.Id, ct).ConfigureAwait(false);
        DiscardOwnedPart(record, temporaryRoot, cleanupDeferred);
        // The two rows have different writers/transactions. Reconcile each half independently after a crash.
        if (record.SourceUrl.Length != 0 || record.Status != DownloaderStatus.ManualActionRequired ||
            record.Error != NewLinkMessage)
            await repository.SaveDownloadAsync(record with
            {
                SourceUrl = "", Status = DownloaderStatus.ManualActionRequired, Error = NewLinkMessage
            }, ct).ConfigureAwait(false);
        if (entry.Status != DownloaderStatus.ManualActionRequired || entry.Error != NewLinkMessage)
        {
            entry.Status = DownloaderStatus.ManualActionRequired;
            entry.Error = NewLinkMessage;
            await repository.SaveEntryAsync(entry, ct).ConfigureAwait(false);
        }
        return true;
    }

    internal static void DiscardOwnedPart(DownloaderDownloadRecord record, string temporaryRoot, Action cleanupDeferred)
    {
        try { DeleteExactPart(record, temporaryRoot); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        {
            cleanupDeferred(); // Defer collection without restarting the retired grant or aborting other recovery.
        }
    }

    // Delete only the exact persisted part belonging to a retired transient grant. Do not
    // enumerate the directory or delete legacy/foreign paths, assembled archives, or reparse targets.
    private static void DeleteExactPart(DownloaderDownloadRecord record, string temporaryRoot)
    {
        if (record.SourceUrl.Length != 0 || !Path.IsPathFullyQualified(record.TemporaryPath))
            return;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(temporaryRoot));
        var path = Path.GetFullPath(record.TemporaryPath);
        if (!string.Equals(root, Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase))
            return;
        var parts = Path.GetFileName(path).Split('.');
        if (parts.Length != 4 || parts[0] != record.EntryId.ToString("N") ||
            !Guid.TryParseExact(parts[1], "N", out _) || !parts[3].Equals("part", StringComparison.OrdinalIgnoreCase))
            return;
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
            File.Delete(path);
    }
}

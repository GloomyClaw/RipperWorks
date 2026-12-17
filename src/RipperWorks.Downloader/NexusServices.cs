using RipperWorks.Core;

namespace RipperWorks.Downloader;

public sealed record NexusUrlResolution(
    NexusModMetadata Metadata,
    NexusFileInfo? SelectedFile,
    bool RequiresFileSelection)
{
    internal bool IsProtected { get; init; }
    internal CancellationToken Session { get; init; }
    internal CancellationToken ProtectedAccess { get; init; }
}

public sealed class NexusDownloadCoordinator(
    IDownloaderRepository repository,
    INexusApiClient nexus,
    IDownloadQueue queue,
    DownloaderTechnicalLog? technicalLog = null)
    : INexusEntryDownloadCoordinator
{
    private readonly SemaphoreSlim _admission = new(1, 1);
    public UpdateWorkGate? UpdateAdmission { private get; init; }
    internal NexusApiClient? DisplayApi => nexus as NexusApiClient;
    internal NexusFreeDownloadTrace? FreeDownloadTrace { get; init; }

    public async Task<NexusUrlResolution> ResolveUrlAsync(
        string value,
        CancellationToken cancellationToken = default)
    {
        if (!DownloaderLinkParser.TryParseNexusPage(value, out var page) ||
            page is null)
        {
            throw new InvalidOperationException("Unsupported Nexus URL.");
        }
        if (nexus is NexusApiClient product)
        {
            var operation = await product.BeginOperationAsync(page.GameDomain, cancellationToken);
            return await ResolveProductSelectionAsync(operation, page, false, cancellationToken);
        }
        var metadata = await nexus.GetModAsync(page.GameDomain, page.ModId, cancellationToken);
        if (page.FileId is { } requested)
        {
            var exact = ExactFile(metadata, new NxmLink(page.GameDomain, page.ModId, requested, "", 0));
            return new NexusUrlResolution(metadata, exact, false);
        }
        var selected = metadata.Files.Count == 1 ? metadata.Files[0] : null;
        return new NexusUrlResolution(
            metadata,
            selected,
            selected is null && metadata.Files.Count > 1);
    }

    public async Task<NexusModMetadata> GetModMetadataAsync(
        string gameDomain,
        long modId,
        CancellationToken cancellationToken = default)
    {
        return await nexus.GetModMetadataOnlyAsync(
            gameDomain,
            modId,
            cancellationToken);
    }

    internal async Task<NexusUrlResolution> GetScopedModMetadataAsync(
        string gameDomain, long modId, CancellationToken cancellationToken)
    {
        if (nexus is not NexusApiClient product)
            return new(await GetModMetadataAsync(gameDomain, modId, cancellationToken), null, false);
        var operation = await product.BeginOperationAsync(gameDomain, cancellationToken);
        return await ResolveProductSelectionAsync(operation, new(gameDomain, modId, null), true, cancellationToken);
    }

    private static async Task<NexusUrlResolution> ResolveProductSelectionAsync(NexusApiClient operation,
        NexusPageLink page, bool unresolved, CancellationToken ct)
    {
        var (metadata, access) = await operation.ReadDownloadSelectionAsync(page.GameDomain, page.ModId, page.FileId, unresolved, ct);
        var selected = metadata.Files.Count == 1 ? metadata.Files[0] : null;
        return new(metadata, selected, metadata.Files.Count > 1)
        {
            IsProtected = access is not null,
            Session = operation.SessionCancellation,
            ProtectedAccess = access?.Revocation ?? default
        };
    }

    internal async Task<DownloaderEntry> AddChosenAsync(NexusUrlResolution resolution, NexusFileInfo file,
        string sourceUrl, CancellationToken ct = default)
    {
        if (!resolution.IsProtected)
            return await AddResolvedAsync(resolution.Metadata, file, sourceUrl, ct);
        if (nexus is not NexusApiClient product || !resolution.Metadata.Files.Contains(file))
            throw NexusAuthorizedReadTransport.Invalid();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, resolution.Session, resolution.ProtectedAccess);
        var operation = await product.BeginOperationAsync(resolution.Metadata.GameDomain, lifetime.Token);
        if (operation.SessionCancellation != resolution.Session)
            throw new OperationCanceledException(lifetime.Token);
        var access = await operation.OpenProtectedIfAdultAsync(resolution.Metadata.GameDomain, resolution.Metadata.ModId, lifetime.Token)
            ?? throw NexusAuthorizedReadTransport.Invalid();
        var verified = (await access.ReadExactAsync(file.FileId, lifetime.Token)).Archive;
        if (file != verified)
            throw NexusAuthorizedReadTransport.Invalid();
        return await AddResolvedAsync(access.NeutralMetadata(), access.ForStorage(verified), sourceUrl, lifetime.Token);
    }

    public async Task<DownloaderEntry> AddResolvedAsync(
        NexusModMetadata metadata,
        NexusFileInfo file,
        string sourceUrl,
        CancellationToken cancellationToken = default)
    {
        using var updateAdmission = UpdateAdmission?.Acquire();
        // Serialize exact-row reuse with concurrent NXM admission.
        await _admission.WaitAsync(cancellationToken);
        try { return await AddResolvedCoreAsync(metadata, file, cancellationToken); }
        finally { _admission.Release(); }
    }

    private async Task<DownloaderEntry> AddResolvedCoreAsync(
        NexusModMetadata metadata, NexusFileInfo file, CancellationToken cancellationToken)
    {
        var existing = (await repository.LoadEntriesAsync(cancellationToken))
            .FirstOrDefault(entry =>
                entry.NexusModId == metadata.ModId &&
                entry.NexusFileId == file.FileId &&
                string.Equals(
                    entry.GameDomain,
                    metadata.GameDomain,
                    StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }
        var entry = CreateEntry(metadata, file, CanonicalPage(metadata, file));
        await repository.SaveEntryAsync(entry, cancellationToken);
        return entry;
    }

    public async Task<DownloaderEntry> ProcessNxmAsync(
        string value,
        CancellationToken cancellationToken = default)
    {
        using var updateAdmission = UpdateAdmission?.Acquire();
        var link = RequireNxm(value);
        await _admission.WaitAsync(cancellationToken);
        try
        {
            var existing = (await repository.LoadEntriesAsync(cancellationToken))
                .FirstOrDefault(e => IsAlreadyAccepted(e, link));
            if (existing is not null)
            {
                if (nexus is NexusApiClient product)
                    await product.ValidateFreeAdmissionAsync(link, cancellationToken);
                return existing;
            }
            var (metadata, file, downloadUri, session, _, resource) = await ResolveAdmittedDownloadAsync(link, cancellationToken);
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session, resource);
            admission.Token.ThrowIfCancellationRequested();
            var entry = await AddResolvedCoreAsync(metadata, file, admission.Token);
            EnsureFresh(link);
            await QueueTransientAsync(entry, downloadUri, admission.Token);
            return entry;
        }
        finally { _admission.Release(); }
    }

    public async Task<DownloaderEntry> ProcessNxmForEntryAsync(
        Guid entryId,
        string value,
        CancellationToken cancellationToken = default)
    {
        using var updateAdmission = UpdateAdmission?.Acquire();
        FreeDownloadTrace?.Record(NexusFreeDownloadStage.PlannedActivationReceived);
        NxmLink link;
        try
        {
            link = RequireNxm(value);
        }
        catch (InvalidOperationException)
        {
            FreeDownloadTrace?.Record(NexusFreeDownloadStage.NxmInvalidOrExpired);
            throw;
        }
        await _admission.WaitAsync(cancellationToken);
        try
        {
            var entry = await repository.LoadEntryAsync(entryId, cancellationToken) ??
                throw new InvalidOperationException("The current Downloader entry no longer exists.");
            technicalLog?.Invoke("NexusFileCaptured", entry, null);
            if (!MatchesPlannedActivation(entry, link))
            {
                FreeDownloadTrace?.Record(NexusFreeDownloadStage.PlannedIdentityRejected);
                throw new InvalidOperationException("The selected Nexus file does not match the planned mod and file.");
            }
            FreeDownloadTrace?.Record(NexusFreeDownloadStage.PlannedIdentityMatched);
            if (IsAlreadyAccepted(entry, link))
            {
                if (nexus is NexusApiClient product)
                    await product.ValidateFreeAdmissionAsync(link, cancellationToken);
                return entry;
            }
            var (metadata, file, downloadUri, session, isProtected, resource) =
                await ResolveAdmittedDownloadAsync(link, cancellationToken, FreeDownloadTrace);
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session, resource);
            admission.Token.ThrowIfCancellationRequested();
            technicalLog?.Invoke("NexusFreeLinkResolved", entry, null);
            if (entry.NexusFileId != file.FileId)
                entry.NexusFileUuid = "";
            ApplyMetadata(entry, metadata, file);
            if (isProtected)
            {
                entry.Name = metadata.Name;
                entry.Author = entry.Category = entry.Description = "";
                entry.ArchiveFileName = file.FileName;
            }
            await repository.SaveEntryAsync(entry, admission.Token);
            technicalLog?.Invoke("MetadataUpdated", entry, null);
            EnsureFresh(link);
            await QueueTransientAsync(entry, downloadUri, admission.Token);
            return entry;
        }
        finally { _admission.Release(); }
    }

    public async Task<DownloaderEntry> QueueKnownFileAsync(
        Guid entryId,
        CancellationToken cancellationToken = default)
    {
        var entry = await repository.LoadEntryAsync(
            entryId,
            cancellationToken) ??
            throw new InvalidOperationException(
                "The Downloader entry no longer exists.");
        if (entry.NexusModId is not { } modId ||
            entry.NexusFileId is not { } fileId)
        {
            throw new InvalidOperationException(
                "A precise Nexus file has not been selected.");
        }
        var metadata = await nexus.GetModAsync(entry.GameDomain, modId, cancellationToken);
        var file = ExactFile(metadata, new NxmLink(entry.GameDomain, modId, fileId, "", 0));
        var downloadUri = RequireTransportUri(await nexus.GetDownloadLinkAsync(
            entry.GameDomain, modId, fileId, cancellationToken));
        ApplyMetadata(entry, metadata, file);
        await repository.SaveEntryAsync(entry, cancellationToken);
        await QueueTransientAsync(entry, downloadUri, cancellationToken);
        return entry;
    }

    public async Task<DownloaderEntry> QueueDirectForEntryAsync(
        Guid entryId,
        Uri downloadUri,
        CancellationToken cancellationToken = default)
    {
        var entry = await repository.LoadEntryAsync(
            entryId,
            cancellationToken) ??
            throw new InvalidOperationException(
                "The Downloader entry no longer exists.");
        if (entry.Source == DownloaderSource.Nexus || entry.NexusModId.HasValue || entry.NexusFileId.HasValue ||
            DownloaderLinkParser.TryParseNexusPage(entry.Url, out _))
            throw new NexusAuthenticatedFeatureUnavailableException();
        await QueueTransientAsync(entry, RequireTransportUri(downloadUri), cancellationToken);
        return entry;
    }

    private async Task<NexusFreeDownloadGrant> ResolveAdmittedDownloadAsync(NxmLink link,
        CancellationToken cancellationToken, NexusFreeDownloadTrace? trace = null)
    {
        if (nexus is NexusApiClient product)
            return await product.ResolveFreeDownloadAsync(link, cancellationToken, trace);
        var metadata = await nexus.GetModAsync(link.GameDomain, link.ModId, cancellationToken);
        var file = ExactFile(metadata, link);
        return new(metadata, file, await PrepareDownloadAsync(nexus, link, cancellationToken), default);
    }

    private static bool IsAlreadyAccepted(DownloaderEntry entry, NxmLink link) =>
        entry.Source == DownloaderSource.Nexus && entry.NexusModId == link.ModId && entry.NexusFileId == link.FileId &&
        string.Equals(entry.GameDomain, link.GameDomain, StringComparison.OrdinalIgnoreCase) &&
        (entry.Status is DownloaderStatus.Waiting or DownloaderStatus.Downloading or DownloaderStatus.Downloaded ||
         PublicationStatusPolicy.IsPending(entry.Status));

    private static NexusFileInfo ExactFile(NexusModMetadata metadata, NxmLink link)
    {
        if (metadata.ModId != link.ModId || !string.Equals(metadata.GameDomain, link.GameDomain,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Nexus returned a different mod.");
        var files = metadata.Files.Where(file => file.FileId == link.FileId).Take(2).ToArray();
        return files.Length == 1 ? files[0] :
            throw new InvalidOperationException("Nexus did not confirm the selected file.");
    }

    private static bool MatchesPlannedActivation(DownloaderEntry entry, NxmLink link)
    {
        var target = PlannedTarget(entry);
        return target is not null && target.ModId == link.ModId &&
            string.Equals(target.GameDomain, link.GameDomain, StringComparison.OrdinalIgnoreCase) &&
            (!target.FileId.HasValue || target.FileId == link.FileId);
    }

    internal static NexusPageLink? PlannedTarget(DownloaderEntry entry)
    {
        DownloaderLinkParser.TryParseNexusPage(entry.Url, out var page);
        var modId = entry.NexusModId ?? page?.ModId;
        var domain = string.IsNullOrWhiteSpace(entry.GameDomain) ? page?.GameDomain : entry.GameDomain;
        var isUpdate = NexusUpdateClassifier.IsUpdateAvailable(entry);
        if (page is not null && (modId != page.ModId ||
            !string.Equals(domain, page.GameDomain, StringComparison.OrdinalIgnoreCase) ||
            (!isUpdate && entry.NexusFileId.HasValue && page.FileId.HasValue && entry.NexusFileId != page.FileId)))
            return null;
        var fileId = isUpdate ? entry.AvailableFileId : entry.NexusFileId ?? page?.FileId;
        return modId is > 0 && !string.IsNullOrWhiteSpace(domain)
            ? new NexusPageLink(domain, modId.Value, fileId)
            : null;
    }

    private static NxmLink RequireNxm(string value)
    {
        if (!DownloaderLinkParser.TryParseNxm(value, out var link) || link is null)
            throw new InvalidOperationException("Invalid NXM link.");
        EnsureFresh(link);
        return link;
    }

    private static void EnsureFresh(NxmLink link)
    {
        if (link.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || link.Expires > 253402300799L)
            throw new InvalidOperationException("The Nexus link expired or has an invalid expiry. Request a new link.");
    }

    private static async Task<Uri> PrepareDownloadAsync(INexusApiClient api, NxmLink link, CancellationToken ct)
    {
        EnsureFresh(link);
        var uri = await api.GetDownloadLinkAsync(link, ct);
        EnsureFresh(link);
        return RequireTransportUri(uri);
    }

    private static Uri RequireTransportUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.Port == 443
            ? uri : throw new InvalidOperationException("Nexus did not provide a permitted download URL.");

    private Task QueueTransientAsync(DownloaderEntry entry, Uri uri, CancellationToken ct) =>
        queue is DownloadQueue owned ? owned.EnqueueTransientNexusAsync(entry, uri, ct) : queue.EnqueueAsync(entry, uri, ct);

    private static string CanonicalPage(NexusModMetadata metadata, NexusFileInfo file) =>
        FormattableString.Invariant($"https://www.nexusmods.com/{Uri.EscapeDataString(metadata.GameDomain)}/mods/{metadata.ModId}?file_id={file.FileId}");

    private static DownloaderEntry CreateEntry(
        NexusModMetadata metadata,
        NexusFileInfo file,
        string sourceUrl) =>
        new()
        {
            Name = metadata.Name,
            Category = metadata.Category,
            Source = DownloaderSource.Nexus,
            Author = metadata.Author,
            Url = sourceUrl,
            GameDomain = metadata.GameDomain,
            NexusModId = metadata.ModId,
            NexusFileId = file.FileId,
            Version = NexusVersionResolver.Resolve(
                file.Version,
                metadata.Version,
                string.Empty),
            ArchiveFileName = NexusMetadataMerge.IsMeaningful(
                file.FileName)
                ? file.FileName
                : string.Empty,
            Status = DownloaderStatus.Ready,
            Size = file.Size,
            Description = string.IsNullOrWhiteSpace(file.Name)
                ? metadata.Description
                : file.Name,
            UpdatedAt = file.UpdatedAt ?? metadata.UpdatedAt
        };

    private static void ApplyMetadata(
        DownloaderEntry entry,
        NexusModMetadata metadata,
        NexusFileInfo file) =>
        NexusMetadataMerge.Apply(entry, metadata, file);
}

public static class NexusMetadataMerge
{
    private static readonly HashSet<string> EmptyValues =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Не определено",
            "Сверить на странице",
            "Сверить в разделе Files",
            "—",
            "-"
        };

    public static bool IsMeaningful(string? value)
    {
        var normalized = value?.Trim();
        return !string.IsNullOrWhiteSpace(normalized) &&
            !EmptyValues.Contains(normalized);
    }

    public static void Apply(
        DownloaderEntry entry,
        NexusModMetadata metadata,
        NexusFileInfo file)
    {
        ArgumentNullException.ThrowIfNull(entry);
        entry.Source = DownloaderSource.Nexus;
        entry.GameDomain = metadata.GameDomain;
        entry.NexusModId = metadata.ModId;
        entry.NexusFileId = file.FileId;
        if (IsMeaningful(metadata.Name))
            entry.Name = metadata.Name.Trim();
        entry.Version = NexusVersionResolver.Resolve(
            file.Version,
            metadata.Version,
            entry.Version);
        if (IsMeaningful(file.FileName))
            entry.ArchiveFileName = file.FileName.Trim();
        if (file.Size > 0)
            entry.Size = file.Size;
        if (IsMeaningful(metadata.Author))
            entry.Author = metadata.Author.Trim();
        if (IsMeaningful(metadata.Category))
            entry.Category = metadata.Category.Trim();
        if (IsMeaningful(file.Name))
            entry.Description = file.Name.Trim();
        else if (IsMeaningful(metadata.Description))
            entry.Description = metadata.Description.Trim();
        entry.UpdatedAt =
            file.UpdatedAt ??
            metadata.UpdatedAt ??
            entry.UpdatedAt;
        entry.Status = DownloaderStatus.Ready;
    }
}

public static class NexusVersionResolver
{
    private static readonly HashSet<string> Placeholders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Сверить в разделе Files",
            "Сверить на странице",
            "Не определено",
            "—",
            "-",
            "Check on page",
            "Check in Files",
            "Undefined"
        };

    public static string Resolve(
        string? fileVersion,
        string? modVersion,
        string? currentVersion)
    {
        foreach (var value in new[]
                 {
                     fileVersion,
                     modVersion,
                     currentVersion
                 })
        {
            var normalized = value?.Trim();
            if (!string.IsNullOrWhiteSpace(normalized) &&
                !Placeholders.Contains(normalized))
            {
                return normalized;
            }
        }
        return "Не определено";
    }
}

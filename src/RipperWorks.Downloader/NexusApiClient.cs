using RipperWorks.Core;

namespace RipperWorks.Downloader;

internal sealed record NexusFreeDownloadGrant(NexusModMetadata Metadata, NexusFileInfo File, Uri DownloadUri,
    CancellationToken Session, bool IsProtected = false, CancellationToken ResourceAccess = default);

public sealed class NexusApiClient : INexusApiClient, INexusUpdateApiClient
{
    private readonly NexusAuthorizedReadTransport? _read;
    private readonly NexusAuthorizedReadTransport.Operation? _operation;

    // An unbound client must never send authenticated requests.
    public NexusApiClient(HttpClient client) => ArgumentNullException.ThrowIfNull(client);

    internal NexusApiClient(NexusAuthorizedReadTransport read) => _read = read;

    private NexusApiClient(NexusAuthorizedReadTransport.Operation operation) => _operation = operation;

    internal async Task<NexusApiClient> BeginOperationAsync(string gameDomain, CancellationToken ct) =>
        new(await RequireAsync(gameDomain, ct).ConfigureAwait(false));

    internal CancellationToken SessionCancellation => _operation?.SessionCancellation ?? default;
    internal NexusAuthorizedReadTransport? AuthorizedTransport => _read;

    internal void OnDisplaySessionChanged(CancellationToken session) => _read?.DisplayAccess.ObserveGeneration(session);
    internal void ResetDisplayAccess() => (_read?.DisplayAccess ?? _operation?.DisplayAccess)?.Reset();

    internal async Task PrimeDisplayPreferenceAsync(CancellationToken ct)
    {
        var read = await RequireAsync(NexusAuthorizedReadTransport.GameDomain, ct).ConfigureAwait(false);
        if (read.HasAccount)
            _ = await CachedPreferenceAsync(read, ct).ConfigureAwait(false);
    }

    internal bool TryGetCachedAdultDisplay(string domain, long modId, out NexusModDisplaySnapshot? display)
    {
        display = null;
        if (!string.Equals(domain, NexusAuthorizedReadTransport.GameDomain, StringComparison.OrdinalIgnoreCase) ||
            _read?.DisplayAccess.TryGetResource(modId, out var resource) != true || resource is null)
            return false;
        display = new(resource.Metadata, IsAdult: true, Revocation: resource.Revocation);
        return display.IsCurrent();
    }
    internal async Task ValidateFreeAdmissionAsync(NxmLink link, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NexusAuthorizedReadTransport.RequireFreeAdmission(link);
        var read = await RequireAsync(link.GameDomain, cancellationToken).ConfigureAwait(false);
        read.RequireAdmissionAccount(link);
    }

    public async Task<NexusModMetadata> GetModAsync(string gameDomain, long modId,
        CancellationToken cancellationToken = default)
    {
        var read = await RequireAsync(gameDomain, cancellationToken).ConfigureAwait(false);
        if (await OpenProtectedIfAdultAsync(read, modId, cancellationToken).ConfigureAwait(false) is { } protectedFiles)
            return protectedFiles.NeutralMetadata(await protectedFiles.ReadChoicesAsync(cancellationToken).ConfigureAwait(false));
        var metadata = await ReadModAsync(read, modId, cancellationToken).ConfigureAwait(false);
        var files = await ReadFilesAsync(read, modId, cancellationToken).ConfigureAwait(false);
        return metadata with { Files = files.OrderByDescending(file => file.UpdatedAt).ToArray() };
    }

    public async Task<NexusModMetadata> GetModMetadataOnlyAsync(string gameDomain, long modId,
        CancellationToken cancellationToken = default)
    {
        var read = await RequireAsync(gameDomain, cancellationToken).ConfigureAwait(false);
        await RequireNonAdultAsync(read, modId, cancellationToken).ConfigureAwait(false);
        return await ReadModAsync(read, modId, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<(NexusModMetadata Metadata, NexusProtectedFileAccess? Access)> ReadDownloadSelectionAsync(
        string gameDomain, long modId, long? exactId, bool unresolved, CancellationToken ct)
    {
        var read = await RequireAsync(gameDomain, ct).ConfigureAwait(false);
        var access = await OpenProtectedIfAdultAsync(read, modId, ct).ConfigureAwait(false);
        if (access is not null)
        {
            IReadOnlyList<NexusFileInfo> files = exactId is { } requested
                ? [(await access.ReadExactAsync(requested, ct).ConfigureAwait(false)).Archive]
                : await access.ReadChoicesAsync(ct).ConfigureAwait(false);
            return (access.NeutralMetadata(files), access);
        }
        var mod = await ReadModAsync(read, modId, ct).ConfigureAwait(false);
        if (exactId is { } numeric)
            return (mod with { Files = [await ReadVerifiedFileAsync(read, modId, numeric, ct).ConfigureAwait(false)] }, null);
        return unresolved ? (mod, null) : (mod with
        {
            Files = (await ReadFilesAsync(read, modId, ct).ConfigureAwait(false)).OrderByDescending(file => file.UpdatedAt).ToArray()
        }, null);
    }

    internal async Task<NexusProtectedFileAccess?> OpenProtectedIfAdultAsync(string domain, long modId, CancellationToken ct) =>
        await OpenProtectedIfAdultAsync(await RequireAsync(domain, ct).ConfigureAwait(false), modId, ct).ConfigureAwait(false);

    private static async Task<NexusProtectedFileAccess?> OpenProtectedIfAdultAsync(
        NexusAuthorizedReadTransport.Operation read, long modId, CancellationToken ct) =>
        await ReadClassificationAsync(read, modId, ct).ConfigureAwait(false) == NexusAdultContentClassification.Adult
            ? await NexusProtectedFileAccess.OpenAsync(read, modId, ct).ConfigureAwait(false) : null;

    internal async Task<NexusModDisplaySnapshot> GetModDisplayAsync(string gameDomain, long modId,
        CancellationToken ct)
    {
        var read = await RequireAsync(gameDomain, ct).ConfigureAwait(false);
        var classification = await ReadClassificationAsync(read, modId, ct).ConfigureAwait(false);
        if (classification == NexusAdultContentClassification.NonAdult)
        {
            return await read.DisplayAccess.OrdinaryAsync(read.SessionCancellation, modId, async token =>
                new(await ReadModAsync(read, modId, token).ConfigureAwait(false), read.SessionCancellation, Revocation: token),
                ct).ConfigureAwait(false);
        }

        try
        {
            var resource = await NexusProtectedFileAccess.GetResourceAsync(read, modId, ct).ConfigureAwait(false);
            return new(resource.Metadata, read.SessionCancellation, true, resource.Revocation);
        }
        catch (NexusApiReadException failure)
        {
            throw new NexusApiReadException(failure.Reason, isKnownAdult: true);
        }
    }

    internal async Task VerifyProtectedFileActionAsync(string domain, long modId, CancellationToken ct)
    {
        var read = await RequireAsync(domain, ct).ConfigureAwait(false);
        _ = await read.DisplayAccess.FileReadinessAsync(read.SessionCancellation, modId, async token =>
        {
            var access = await OpenProtectedIfAdultAsync(read, modId, token).ConfigureAwait(false)
                ?? throw NexusAuthorizedReadTransport.Invalid();
            await access.VerifyAnyChoiceAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    internal async Task<NexusFileInfo> GetVerifiedFileAsync(string gameDomain, long modId, long fileId,
        CancellationToken cancellationToken)
    {
        var read = await RequireAsync(gameDomain, cancellationToken).ConfigureAwait(false);
        await RequireNonAdultAsync(read, modId, cancellationToken).ConfigureAwait(false);
        return await ReadVerifiedFileAsync(read, modId, fileId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<NexusFileInfo> ReadVerifiedFileAsync(NexusAuthorizedReadTransport.Operation read,
        long modId, long fileId, CancellationToken cancellationToken)
    {
        var graphFiles = await read.ReadAsync(NexusApiRead.GraphFiles, modId, 0, null,
            json => NexusReadResponse.GraphFiles(json, modId), cancellationToken).ConfigureAwait(false);
        if (!graphFiles.Contains(fileId))
            throw new NexusApiReadException(NexusApiReadFailure.NotFound);
        return await read.ReadAsync(NexusApiRead.File, modId, fileId, null,
            json => NexusReadResponse.File(json, modId, fileId), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlySet<long>> GetModFileIdsAsync(string gameDomain, long modId,
        CancellationToken cancellationToken = default)
    {
        var read = await RequireAsync(gameDomain, cancellationToken).ConfigureAwait(false);
        await RequireNonAdultAsync(read, modId, cancellationToken).ConfigureAwait(false);
        var files = await ReadFilesAsync(read, modId, cancellationToken).ConfigureAwait(false);
        return files.Select(file => file.FileId).ToHashSet();
    }

    internal async Task<(IReadOnlySet<long>? OrdinaryIds, NexusProtectedFileAccess? Access)> OpenUpdateAsync(
        string gameDomain, long modId, CancellationToken ct)
    {
        var read = await RequireAsync(gameDomain, ct).ConfigureAwait(false);
        var access = await OpenProtectedIfAdultAsync(read, modId, ct).ConfigureAwait(false);
        if (access is not null)
            return (null, access);
        var files = await ReadFilesAsync(read, modId, ct).ConfigureAwait(false);
        return (files.Select(file => file.FileId).ToHashSet(), null);
    }

    public async Task<NexusUpdateFileVersion?> GetFileVersionByGameScopedIdAsync(string gameDomain,
        long numericFileId, CancellationToken cancellationToken = default)
    {
        var (version, _) = await ReadScopedUpdateVersionAsync(gameDomain, numericFileId, cancellationToken).ConfigureAwait(false);
        return version;
    }

    internal async Task<(NexusUpdateFileVersion? Version, string? Category)> ReadScopedUpdateVersionAsync(string gameDomain,
        long numericFileId, CancellationToken cancellationToken)
    {
        var read = await RequireAsync(gameDomain, cancellationToken).ConfigureAwait(false);
        try
        {
            return await read.ReadAsync(NexusApiRead.ScopedVersion, numericFileId, 0, null,
                json => NexusReadResponse.ScopedUpdateVersion(json, numericFileId), cancellationToken).ConfigureAwait(false);
        }
        catch (NexusApiReadException error) when (error.Reason == NexusApiReadFailure.NotFound) { return (null, null); }
    }

    internal async Task<bool> ProveOrdinarySingletonAsync(string domain, long modId, string parent, CancellationToken ct)
    {
        var read = await RequireAsync(domain, ct).ConfigureAwait(false);
        var opaque = await read.ReadAsync(NexusApiRead.V3Mod, modId, 0, null,
            json => NexusReadResponse.ExactOrdinaryModIdentity(json, modId), ct).ConfigureAwait(false);
        var parents = await read.ReadAsync(NexusApiRead.V3ModFiles, 0, 0, opaque,
            NexusProtectedFileResponse.ReadActiveParents, ct).ConfigureAwait(false);
        return parents.TryGetValue(parent, out var count) && count == 1;
    }

    public async Task<IReadOnlyList<NexusUpdateFileVersion>> GetFileVersionsAsync(string modFileUuid,
        CancellationToken cancellationToken = default)
    {
        var read = await RequireAsync(NexusAuthorizedReadTransport.GameDomain, cancellationToken).ConfigureAwait(false);
        return await read.ReadAsync(NexusApiRead.Versions, 0, 0, modFileUuid,
            json => NexusReadResponse.Versions(json, modFileUuid), cancellationToken).ConfigureAwait(false);
    }

    public async Task<Uri> GetDownloadLinkAsync(NxmLink link, CancellationToken cancellationToken = default) =>
        (await ResolveFreeDownloadAsync(link, cancellationToken).ConfigureAwait(false)).DownloadUri;

    internal async Task<NexusFreeDownloadGrant> ResolveFreeDownloadAsync(
        NxmLink link, CancellationToken cancellationToken, NexusFreeDownloadTrace? trace = null)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            NexusAuthorizedReadTransport.RequireFreeAdmission(link);
            var read = await RequireAsync(link.GameDomain, cancellationToken).ConfigureAwait(false);
            read.RequireAdmissionAccount(link);
            trace?.Record(NexusFreeDownloadStage.FreeProofAndAccountAccepted);
            trace?.Record(NexusFreeDownloadStage.CheckingProviderClassification);
            var access = await OpenProtectedIfAdultAsync(read, link.ModId, cancellationToken).ConfigureAwait(false);
            trace?.Record(NexusFreeDownloadStage.ReadingProviderMod);
            var metadata = access?.NeutralMetadata() ?? await ReadModAsync(read, link.ModId, cancellationToken).ConfigureAwait(false);
            trace?.Record(NexusFreeDownloadStage.CheckingProviderFile);
            var file = access is null
                ? await ReadVerifiedFileAsync(read, link.ModId, link.FileId, cancellationToken).ConfigureAwait(false)
                : access.ForStorage((await access.ReadExactAsync(link.FileId, cancellationToken).ConfigureAwait(false)).Archive);
            trace?.Record(NexusFreeDownloadStage.ProviderIdentityVerified);
            using var grantLifetime = access is null ? null :
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, access.Revocation);
            var uri = await read.ReadFreeDownloadLinkAsync(link, grantLifetime?.Token ?? cancellationToken, trace).ConfigureAwait(false);
            if (access is not null)
                await access.RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
            NexusAuthorizedReadTransport.RequireFreeAdmission(link);
            trace?.Record(NexusFreeDownloadStage.SignedLinkAccepted);
            return new(metadata, file, uri, read.SessionCancellation, access is not null, access?.Revocation ?? default);
        }
        catch (NexusApiReadException error)
        {
            trace?.Record(NexusFreeDownloadStage.ApiFailure, reason: error.Reason);
            throw;
        }
        catch (NexusAuthenticatedFeatureUnavailableException)
        {
            trace?.Record(NexusFreeDownloadStage.NoAuthorizedSession);
            throw;
        }
        catch (OperationCanceledException)
        {
            trace?.Record(NexusFreeDownloadStage.AdmissionCanceled);
            throw;
        }
    }

    public Task<Uri> GetDownloadLinkAsync(string gameDomain, long modId, long fileId,
        CancellationToken cancellationToken = default) => DownloadUnavailable(cancellationToken);

    private static Task<Uri> DownloadUnavailable(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromException<Uri>(new NexusAuthenticatedFeatureUnavailableException());
    }

    private async Task<NexusAuthorizedReadTransport.Operation> RequireAsync(string gameDomain, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(gameDomain, NexusAuthorizedReadTransport.GameDomain, StringComparison.OrdinalIgnoreCase))
            throw NexusAuthorizedReadTransport.Invalid();
        if (_operation is not null)
            return _operation;
        if (_read is null)
            throw new NexusAuthenticatedFeatureUnavailableException();
        return await _read.BeginAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<NexusAdultContentClassification> ReadClassificationAsync(
        NexusAuthorizedReadTransport.Operation read, long modId, CancellationToken ct)
    {
        var classification = await read.DisplayAccess.ClassificationAsync(read.SessionCancellation, modId,
            token => read.ReadAsync(NexusApiRead.GraphMod, modId, 0, null,
                json => NexusReadResponse.GraphMod(json, modId), token), ct).ConfigureAwait(false);
        if (classification == NexusAdultContentClassification.Unknown)
            throw new NexusApiReadException(NexusApiReadFailure.UnknownClassification);
        return classification;
    }

    private static Task<bool?> CachedPreferenceAsync(NexusAuthorizedReadTransport.Operation read, CancellationToken ct) =>
        read.DisplayAccess.PreferenceAsync(read.SessionCancellation,
            token => ReadPreferenceAsync(read, token), ct);

    private static async Task<bool?> ReadPreferenceAsync(NexusAuthorizedReadTransport.Operation read, CancellationToken ct)
    {
        bool? preference;
        try
        {
            preference = await read.ReadAsync(NexusApiRead.GraphAdultPreference, 0, 0, null,
                NexusReadResponse.GraphAdultPreference, ct).ConfigureAwait(false);
        }
        catch (NexusApiReadException failure) when (failure.Reason != NexusApiReadFailure.Unauthorized)
        {
            preference = null;
        }
        ct.ThrowIfCancellationRequested();
        read.SessionCancellation.ThrowIfCancellationRequested();
        return preference;
    }

    internal static async Task RequireAdultOptInAsync(NexusAuthorizedReadTransport.Operation read, CancellationToken ct)
    {
        if (!read.HasAccount)
            throw new NexusApiReadException(NexusApiReadFailure.Restricted, isKnownAdult: true);
        var enabled = await CachedPreferenceAsync(read, ct).ConfigureAwait(false);
        if (enabled != true)
            throw AdultRestriction(enabled);
    }

    // The standalone metadata and direct browser-save paths do not acquire protected file access.
    private static async Task RequireNonAdultAsync(NexusAuthorizedReadTransport.Operation read, long modId, CancellationToken ct)
    {
        if (await ReadClassificationAsync(read, modId, ct).ConfigureAwait(false) == NexusAdultContentClassification.NonAdult)
            return;
        if (!read.HasAccount)
            throw AdultRestriction(null);
        throw AdultRestriction(await CachedPreferenceAsync(read, ct).ConfigureAwait(false));
    }

    private static NexusApiReadException AdultRestriction(bool? enabled) => new(enabled == false
        ? NexusApiReadFailure.AdultPreferenceDisabled : NexusApiReadFailure.Restricted, isKnownAdult: true);

    private static Task<NexusModMetadata> ReadModAsync(NexusAuthorizedReadTransport.Operation read, long modId,
        CancellationToken ct) => read.ReadAsync(NexusApiRead.Mod, modId, 0, null,
        json => NexusReadResponse.Mod(json, modId), ct);

    private static Task<IReadOnlyList<NexusFileInfo>> ReadFilesAsync(NexusAuthorizedReadTransport.Operation read, long modId,
        CancellationToken ct) => read.ReadAsync(NexusApiRead.Files, modId, 0, null,
        json => NexusReadResponse.Files(json, modId), ct);
}

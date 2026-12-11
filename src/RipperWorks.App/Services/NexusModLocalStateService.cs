using RipperWorks.Core;
using RipperWorks.Organizer;

namespace RipperWorks.App.Services;

public sealed class NexusModLocalStateService : INexusModLocalStateService
{
    private static readonly IReadOnlyList<string> EmptyVersions = Array.AsReadOnly(Array.Empty<string>());

    private readonly IShortlistStore _shortlistStore;
    private readonly IDownloaderRepository _downloaderRepository;
    private readonly OrganizerRepository _organizerRepository;

    public NexusModLocalStateService(
        IShortlistStore shortlistStore,
        IDownloaderRepository downloaderRepository,
        OrganizerRepository organizerRepository)
    {
        _shortlistStore = shortlistStore ?? throw new ArgumentNullException(nameof(shortlistStore));
        _downloaderRepository = downloaderRepository ?? throw new ArgumentNullException(nameof(downloaderRepository));
        _organizerRepository = organizerRepository ?? throw new ArgumentNullException(nameof(organizerRepository));
    }

    public async Task<NexusModLocalState> QueryAsync(
        string gameDomain,
        long nexusModId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDomain);
        if (nexusModId <= 0)
            throw new ArgumentOutOfRangeException(nameof(nexusModId), "Nexus mod ID must be positive.");

        return (await QueryBatchAsync([(gameDomain, nexusModId)], cancellationToken).ConfigureAwait(false)).Single();
    }

    internal async Task<IReadOnlyList<NexusModLocalState>> QueryBatchAsync(
        IReadOnlyCollection<(string Game, long Mod)> identities, CancellationToken cancellationToken)
    {
        if (identities.Count == 0)
            return [];

        // SQLite async APIs can perform synchronous work before their first incomplete await.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (cancellationToken.IsCancellationRequested)
            await Task.FromCanceled(cancellationToken).ConfigureAwait(false);
        var shortlistTask = _shortlistStore.LoadEntriesAsync(cancellationToken);
        var downloaderTask = _downloaderRepository.LoadEntriesAsync(cancellationToken);
        var libraryTask = _organizerRepository.LoadLibraryModsAsync(cancellationToken);

        await Task.WhenAll(shortlistTask, downloaderTask, libraryTask).ConfigureAwait(false);

        var shortlisted = (await shortlistTask.ConfigureAwait(false))
            .Select(entry => (entry.GameDomain.Trim().ToLowerInvariant(), entry.NexusModId)).ToHashSet();
        var allDownloaderEntries = await downloaderTask.ConfigureAwait(false);
        var allLibraryMods = await libraryTask.ConfigureAwait(false);

        var downloads = allDownloaderEntries.Where(entry => entry.Source == DownloaderSource.Nexus && entry.NexusModId.HasValue)
            .ToLookup(entry => (entry.GameDomain?.Trim().ToLowerInvariant(), entry.NexusModId!.Value));
        var mods = allLibraryMods.Where(mod => mod.Source == PackageSource.Nexus && mod.NexusModId.HasValue)
            .ToLookup(mod => (mod.GameDomain?.Trim().ToLowerInvariant(), mod.NexusModId!.Value));
        return identities.Select(identity => (Game: identity.Game.Trim().ToLowerInvariant(), identity.Mod)).Distinct()
            .Select(identity => CreateState(identity.Game, identity.Mod, shortlisted.Contains(identity),
                downloads[identity], mods[identity].FirstOrDefault())).ToArray();
    }

    private static NexusModLocalState CreateState(string canonicalDomain, long nexusModId, bool isShortlisted,
        IEnumerable<DownloaderEntry> matchingDownloads, LibraryModRecord? matchingMod)
    {
        var isInDownloader = matchingDownloads.Any();
        var isDownloaded = matchingDownloads.Any(e => e.Status == DownloaderStatus.Downloaded);

        var isInLibrary = matchingMod is not null;
        var localVersions = matchingMod is not null
            ? Array.AsReadOnly(matchingMod.Archives
                .Select(a => a.EffectiveVersion)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
                .ToArray())
            : EmptyVersions;

        var isInstalled = matchingMod is not null && matchingMod.InstalledArchives.Count > 0;

        string? installedVersion = null;
        if (matchingMod is not null && isInstalled)
        {
            var distinctInstalledVersions = matchingMod.InstalledArchives
                .Select(a => a.EffectiveVersion)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctInstalledVersions.Count == 1)
            {
                installedVersion = distinctInstalledVersions[0];
            }
        }

        return new NexusModLocalState
        {
            GameDomain = canonicalDomain,
            NexusModId = nexusModId,
            IsShortlisted = isShortlisted,
            IsInDownloader = isInDownloader,
            IsDownloaded = isDownloaded,
            IsInLibrary = isInLibrary,
            LocalVersions = localVersions,
            IsInstalled = isInstalled,
            InstalledVersion = installedVersion
        };
    }
}

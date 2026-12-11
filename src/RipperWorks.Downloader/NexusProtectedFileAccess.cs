using System.Text.Json;
using RipperWorks.Core;
using static RipperWorks.Downloader.NexusAuthorizedReadTransport;
using static RipperWorks.Downloader.NexusProtectedFileResponse;

namespace RipperWorks.Downloader;

internal sealed record NexusProtectedResource(NexusModMetadata Metadata, string OpaqueMod,
    (long NumericId, string VersionId)? Main, CancellationToken Revocation);

// Bound to one authenticated operation and one exact resource; never a durable permission.
internal sealed class NexusProtectedFileAccess(
    Operation read, long modId, string opaqueMod, (long NumericId, string VersionId)? main, CancellationToken revocation)
{
    internal sealed record ExactFile(NexusFileInfo Archive, NexusUpdateFileVersion Version,
        IReadOnlyList<NexusUpdateFileVersion> Lineage);

    internal static async Task<NexusProtectedFileAccess> OpenAsync(Operation read, long modId, CancellationToken ct)
    {
        var value = await GetResourceAsync(read, modId, ct).ConfigureAwait(false);
        return new(read.ForResource(modId, value.Revocation), modId, value.OpaqueMod, value.Main, value.Revocation);
    }

    internal static async Task<NexusProtectedResource> GetResourceAsync(Operation read, long modId, CancellationToken ct)
    {
        return await read.DisplayAccess.ResourceAsync(read.SessionCancellation, modId, async token =>
        {
            await NexusApiClient.RequireAdultOptInAsync(read, token).ConfigureAwait(false);
            var value = await read.ReadAsync(NexusApiRead.V3ProtectedMod, modId, 0, null,
                root => ReadResource(modId, root, token), token).ConfigureAwait(false);
            await NexusApiClient.RequireAdultOptInAsync(read, token).ConfigureAwait(false);
            return value;
        }, ct).ConfigureAwait(false);
    }

    private static NexusProtectedResource ReadResource(long modId, JsonElement root, CancellationToken scope)
    {
        var metadata = NexusReadResponse.ProtectedV3Mod(root, modId);
        var data = root.GetProperty("data");
        (long, string)? main = null;
        if (data.TryGetProperty("main_file_version", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            try
            {
                main = (ReadNumber(value, "game_scoped_id"), Opaque(value, "id"));
            }
            catch (Exception failure) when (failure is NexusApiReadException or InvalidOperationException)
            {
                // A missing/unusable main anchor does not invalidate the root or other exact files.
            }
        }
        return new(metadata, Opaque(data, "id"), main, scope);
    }

    internal NexusModMetadata NeutralMetadata(IReadOnlyList<NexusFileInfo>? files = null) =>
        new(GameDomain, modId, $"Nexus Mod #{modId}", "", "", "", null, files ?? []);

    internal CancellationToken Session => read.SessionCancellation;
    internal CancellationToken Revocation => revocation;

    internal NexusFileInfo ForStorage(NexusFileInfo file) => file with
    {
        Name = "",
        FileName = $"nexus-{modId}-{file.FileId}{Path.GetExtension(file.FileName).ToLowerInvariant()}"
    };

    internal async Task RequireCurrentAsync(CancellationToken ct)
    {
        revocation.ThrowIfCancellationRequested();
        await RequireCurrentAsync(read, ct).ConfigureAwait(false);
        revocation.ThrowIfCancellationRequested();
    }

    private static Task RequireCurrentAsync(Operation read, CancellationToken ct) =>
        NexusApiClient.RequireAdultOptInAsync(read, ct);

    internal async Task VerifyAnyChoiceAsync(CancellationToken ct)
    {
        if (main is { } target && await ReadExactCoreAsync(target.NumericId, target.VersionId, ct).ConfigureAwait(false) is not null)
            return;
        // Only a locally missing or explicitly ineligible main permits alternate selection.
        // A provider refusal, malformed file identity or failed permission recheck must stop.
        await RequireCurrentAsync(ct).ConfigureAwait(false);
        _ = await ReadChoicesAsync(ct).ConfigureAwait(false);
    }

    internal async Task<NexusUpdateFileVersion> ReadMainVersionAsync(CancellationToken ct)
    {
        if (main is not { } target)
            throw Missing();
        var scoped = await ReadScopedAsync(target.NumericId, ct).ConfigureAwait(false);
        if (scoped.Identity.VersionUuid != target.VersionId || scoped.Category != "main")
            throw Invalid();
        var parents = await ReadParentsAsync(ct).ConfigureAwait(false);
        _ = await ReadLineageAsync(scoped.Identity, parents, new(), ct).ConfigureAwait(false);
        await RequireCurrentAsync(ct).ConfigureAwait(false);
        return scoped.Identity with { Name = "" };
    }

    internal async Task<ExactFile> ReadExactAsync(long fileId, CancellationToken ct) =>
        await ReadExactCoreAsync(fileId, null, ct).ConfigureAwait(false) ?? throw NoEligibleFiles();

    private async Task<ExactFile?> ReadExactCoreAsync(long fileId, string? exactVersion, CancellationToken ct)
    {
        var ids = await ReadMapAsync(ct).ConfigureAwait(false);
        if (!ids.ContainsKey(fileId))
            throw Missing();
        var scoped = await ReadScopedAsync(fileId, ct).ConfigureAwait(false);
        if (exactVersion is not null && (scoped.Identity.VersionUuid != exactVersion || scoped.Category != "main"))
            throw Invalid();
        if (!IsEligible(scoped))
            return null;
        var parents = await ReadParentsAsync(ct).ConfigureAwait(false);
        var proof = await CompleteAsync(scoped, ids, parents, new(), ct).ConfigureAwait(false);
        await RequireCurrentAsync(ct).ConfigureAwait(false);
        return proof;
    }

    internal async Task<(NexusUpdateFileVersion Version, IReadOnlyList<NexusUpdateFileVersion> Lineage, bool CompleteSingleton)?>
        ReadUpdateLineageAsync(long fileId, CancellationToken ct)
    {
        var ids = await ReadMapAsync(ct).ConfigureAwait(false);
        if (!ids.ContainsKey(fileId))
            return null;
        var (version, category) = await read.ReadAsync(NexusApiRead.ScopedVersion, fileId, 0, null,
            root => NexusReadResponse.ScopedUpdateVersion(root, fileId), ct).ConfigureAwait(false);
        var parents = await ReadParentsAsync(ct).ConfigureAwait(false);
        var chain = await ReadLineageAsync(version, parents, new(), ct).ConfigureAwait(false);
        if (chain.Any(value => !ids.ContainsKey(value.NumericFileId)))
            throw Invalid();
        await RequireCurrentAsync(ct).ConfigureAwait(false);
        var singleton = chain.Count == 1 && category is not null &&
            string.Equals(category, ids[fileId], StringComparison.OrdinalIgnoreCase);
        return (version with { Name = "" }, chain.Select(value => value with { Name = "" }).ToArray(), singleton);
    }

    internal async Task<IReadOnlyList<NexusFileInfo>> ReadChoicesAsync(CancellationToken ct)
    {
        var ids = await ReadMapAsync(ct).ConfigureAwait(false);
        var candidates = ids.Where(pair => pair.Value is "MAIN" or "UPDATE" or "OPTIONAL" or "MISCELLANEOUS").ToArray();
        if (candidates.Length == 0)
            throw NoEligibleFiles();
        var parents = await ReadParentsAsync(ct).ConfigureAwait(false);
        var chains = new Dictionary<string, IReadOnlyList<NexusUpdateFileVersion>>(StringComparer.Ordinal);
        var files = new List<NexusFileInfo>();
        foreach (var (id, category) in candidates)
        {
            var scoped = await ReadScopedAsync(id, ct).ConfigureAwait(false);
            if (!string.Equals(scoped.Category, category, StringComparison.OrdinalIgnoreCase))
                throw Invalid();
            if (IsEligible(scoped))
                files.Add((await CompleteAsync(scoped, ids, parents, chains, ct).ConfigureAwait(false)).Archive);
        }
        await RequireCurrentAsync(ct).ConfigureAwait(false);
        if (files.Count == 0)
            throw NoEligibleFiles();
        return files.OrderByDescending(file => file.UpdatedAt).ThenBy(file => file.FileId).ToArray();
    }

    private Task<IReadOnlyDictionary<long, string>> ReadMapAsync(CancellationToken ct) =>
        read.ReadAsync(NexusApiRead.GraphFiles, modId, 0, null, root => NexusReadResponse.GraphFileCategories(root, modId), ct);

    private Task<IReadOnlyDictionary<string, int>> ReadParentsAsync(CancellationToken ct) =>
        read.ReadAsync(NexusApiRead.V3ModFiles, 0, 0, opaqueMod, ReadActiveParents, ct);

    private Task<VersionDetails> ReadScopedAsync(long numeric, CancellationToken ct) =>
        read.ReadAsync(NexusApiRead.ScopedVersion, numeric, 0, null,
            root => ReadScoped(root, numeric), ct);

    private async Task<ExactFile> CompleteAsync(VersionDetails scoped,
        IReadOnlyDictionary<long, string> ids, IReadOnlyDictionary<string, int> parents,
        Dictionary<string, IReadOnlyList<NexusUpdateFileVersion>> chains, CancellationToken ct)
    {
        var version = scoped.Identity;
        var chain = await ReadLineageAsync(version, parents, chains, ct).ConfigureAwait(false);
        var archive = await read.ReadAsync(NexusApiRead.File, modId, version.NumericFileId, null,
            root => NexusReadResponse.File(root, modId, version.NumericFileId), ct).ConfigureAwait(false);
        if (!ids.TryGetValue(version.NumericFileId, out var category) ||
            !string.Equals(category, scoped.Category, StringComparison.OrdinalIgnoreCase) ||
            archive.Version != version.Version || archive.Size != scoped.Size ||
            !IsArchiveBasename(archive.FileName))
            throw Invalid();
        return new(archive, version with { Name = "" }, chain.Select(value => value with { Name = "" }).ToArray());
    }

    private async Task<IReadOnlyList<NexusUpdateFileVersion>> ReadLineageAsync(NexusUpdateFileVersion version,
        IReadOnlyDictionary<string, int> parents, Dictionary<string, IReadOnlyList<NexusUpdateFileVersion>> chains,
        CancellationToken ct)
    {
        if (!parents.TryGetValue(version.ModFileUuid, out var expectedCount))
            throw Invalid();
        if (!chains.TryGetValue(version.ModFileUuid, out var chain))
        {
            chain = await read.ReadAsync(NexusApiRead.Versions, 0, 0, version.ModFileUuid,
                root => NexusReadResponse.Versions(root, version.ModFileUuid), ct).ConfigureAwait(false);
            if (chain.Count != expectedCount)
                throw Invalid();
            chains.Add(version.ModFileUuid, chain);
        }
        return chain.Any(value => value.NumericFileId == version.NumericFileId && value.VersionUuid == version.VersionUuid &&
            value.Position == version.Position && value.Version == version.Version) ? chain : throw Invalid();
    }

    private static bool IsEligible(VersionDetails scoped) =>
        scoped.Managers && scoped.Scan == "cleared" && scoped.Category is ("main" or "update" or "optional" or "miscellaneous");

    private static NexusApiReadException Missing() => new(NexusApiReadFailure.NotFound, isKnownAdult: true);
    private static NexusApiReadException NoEligibleFiles() => new(NexusApiReadFailure.Restricted, isKnownAdult: true);
}

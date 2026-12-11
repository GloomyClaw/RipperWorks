using System.Net;
using System.Net.Http.Headers;
using System.Globalization;
using System.Text.Json;
using RipperWorks.Core;

namespace RipperWorks.Downloader;

public enum NexusModernRequirementOutcome
{
    Complete,
    AmbiguousSource,
    Failed
}

public sealed record NexusModernRequirementResult
{
    private NexusModernRequirementResult(
        NexusModernRequirementOutcome outcome,
        NexusRequirementSnapshot? snapshot,
        string? selectedFileVersionId,
        NexusRequirementFailure? failure)
    {
        Outcome = outcome;
        Snapshot = snapshot;
        SelectedFileVersionId = selectedFileVersionId;
        Failure = failure;
    }

    public NexusModernRequirementOutcome Outcome { get; }
    public NexusRequirementSnapshot? Snapshot { get; }
    public string? SelectedFileVersionId { get; }
    public NexusRequirementFailure? Failure { get; }
    internal bool IsAccountScoped { get; init; }
    internal CancellationToken? AccountSession { get; init; }
    internal CancellationToken ProtectedAccess { get; init; }

    public static NexusModernRequirementResult Complete(
        NexusRequirementSnapshot snapshot,
        string selectedFileVersionId) =>
        new(NexusModernRequirementOutcome.Complete, snapshot, selectedFileVersionId, null);

    public static NexusModernRequirementResult Ambiguous(string reason) =>
        new(NexusModernRequirementOutcome.AmbiguousSource, null, null, null);

    internal static NexusModernRequirementResult ProtectedLegacy(NexusRequirementSnapshot snapshot) =>
        new(NexusModernRequirementOutcome.Complete, snapshot, null, null);

    public static NexusModernRequirementResult Failed(NexusRequirementFailure failure) =>
        new(NexusModernRequirementOutcome.Failed, null, null, failure);
}

public interface INexusModernRequirementClient
{
    Task<NexusModernRequirementResult> GetModernRequirementsAsync(
        NexusModIdentity mod,
        CancellationToken cancellationToken = default);
}

public sealed class NexusV3RequirementClient : INexusModernRequirementClient
{
    public const string DefaultBaseUrl = "https://api.nexusmods.com/v3";
    private readonly HttpClient _client;
    private readonly string _baseUrl;
    private readonly NexusAuthorizedReadTransport? _authorized;

    public NexusV3RequirementClient(
        HttpClient client,
        string baseUrl = DefaultBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _baseUrl = baseUrl.TrimEnd('/');
    }

    internal NexusV3RequirementClient(HttpClient client, NexusAuthorizedReadTransport authorized)
        : this(client) => _authorized = authorized;

    internal async Task<NexusModernRequirementResult?> TryGetProtectedRequirementsAsync(
        NexusModIdentity mod, CancellationToken ct)
    {
        if (_authorized is null || mod.GameId != NexusAuthorizedReadTransport.GameId)
            return null;
        try
        {
            var read = await _authorized.BeginAsync(ct).ConfigureAwait(false);
            if (!read.HasAccount || await NexusApiClient.ReadClassificationAsync(read, mod.ModId, ct).ConfigureAwait(false) !=
                NexusAdultContentClassification.Adult)
                return null;
            var result = await ExecuteQueryAsync(mod, NexusAuthorizedReadTransport.GameDomain, read, ct,
                knownAdult: true).ConfigureAwait(false);
            return result with { IsAccountScoped = true, AccountSession = read.SessionCancellation };
        }
        catch (NexusAuthenticatedFeatureUnavailableException) { return null; }
        catch (NexusApiReadException) { return null; }
    }

    public async Task<NexusModernRequirementResult> GetModernRequirementsAsync(
        NexusModIdentity mod,
        CancellationToken cancellationToken = default)
    {
        if (mod.GameId <= 0 || mod.ModId <= 0)
        {
            return NexusModernRequirementResult.Failed(new(
                NexusRequirementFailureKind.MalformedIdentity,
                "The queried Nexus mod identity must contain positive IDs."));
        }

        if (!TryGetGameDomain(mod.GameId, out var gameDomain))
        {
            return NexusModernRequirementResult.Failed(new(
                NexusRequirementFailureKind.MalformedIdentity,
                $"Unsupported game ID {mod.GameId}."));
        }

        NexusAuthorizedReadTransport.Operation? read = null;
        try
        {
            if (_authorized is not null)
                read = await _authorized.BeginAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NexusAuthenticatedFeatureUnavailableException)
        {
            return NexusModernRequirementResult.Failed(new(NexusRequirementFailureKind.Http,
                "Nexus authorization is required for file requirements.", HttpStatusCode.Unauthorized)) with
                { IsAccountScoped = true };
        }
        catch (NexusApiReadException failure)
        {
            return NexusModernRequirementResult.Failed(ReadFailure(failure)) with { IsAccountScoped = true };
        }
        var result = await ExecuteQueryAsync(mod, gameDomain, read, cancellationToken).ConfigureAwait(false);
        return read is null ? result : result with { IsAccountScoped = true, AccountSession = read.SessionCancellation };
    }

    private async Task<NexusModernRequirementResult> ExecuteQueryAsync(
        NexusModIdentity mod,
        string gameDomain,
        NexusAuthorizedReadTransport.Operation? read,
        CancellationToken cancellationToken, bool knownAdult = false)
    {
        try
        {
            if (read is not null && (knownAdult ||
                await NexusApiClient.ReadClassificationAsync(read, mod.ModId, cancellationToken).ConfigureAwait(false) ==
                    NexusAdultContentClassification.Adult))
            {
                if (!read.HasAccount)
                    return ProtectedFileRequirementsUnavailable();
                var access = await NexusProtectedFileAccess.OpenAsync(read, mod.ModId, cancellationToken).ConfigureAwait(false);
                var selector = await read.ReadAsync(NexusApiRead.GraphFileProbeSelector, mod.ModId, 0, null,
                    root => NexusReadResponse.FileProbeSelector(root, mod.ModId), cancellationToken).ConfigureAwait(false);
                if (selector.Classification != NexusAdultContentClassification.Adult || selector.Legacy is null)
                    return InvalidShape();
                if (selector.Legacy == true)
                    return await ReadLegacyAsync(read.ForResource(mod.ModId, access.Revocation), access).ConfigureAwait(false);
                var source = await access.ReadMainVersionAsync(cancellationToken).ConfigureAwait(false);
                return await ReadRangesAsync(source.VersionUuid, NexusAdultContentClassification.Adult, access)
                    .ConfigureAwait(false);
            }

            // Step 1: GET /v3/games/{domain}/mods/{modId}
            var modRes = await GetAsync(NexusApiRead.V3Mod, $"/games/{gameDomain}/mods/{mod.ModId}", mod.ModId).ConfigureAwait(false);
            if (modRes.Failure != null) return NexusModernRequirementResult.Failed(modRes.Failure);
            using var modDoc = modRes.Doc;
            if (modDoc == null || !modDoc.RootElement.TryGetProperty("data", out var modData))
            {
                return NexusModernRequirementResult.Failed(new(
                    NexusRequirementFailureKind.InvalidJson,
                    $"Failed to resolve global mod ID for {gameDomain}/{mod.ModId}."));
            }

            var globalModId = modData.GetProperty("id").GetString();
            if (!NexusAuthorizedReadTransport.ValidOpaqueId(globalModId))
                return InvalidShape();

            string? requestedVersion = null;
            string? requestedFile = null;
            long requestedScoped = 0;
            if (read is not null)
            {
                if (!MatchesMod(modData, mod, gameDomain))
                    return InvalidShape();
                if (ReadAdultContent(modData) != NexusAdultContentClassification.NonAdult)
                    return ProtectedFileRequirementsUnavailable();
                if (!modData.TryGetProperty("main_file_version", out var main) || main.ValueKind == JsonValueKind.Null)
                    return NexusModernRequirementResult.Ambiguous("No provider-selected main file version.");
                requestedVersion = main.GetProperty("id").GetString();
                if (!NexusAuthorizedReadTransport.ValidOpaqueId(requestedVersion) ||
                    !TryReadId(main, "game_scoped_id", out requestedScoped))
                    return InvalidShape();
                var exact = await read.ReadAsync(NexusApiRead.ScopedVersion, requestedScoped, 0, null,
                    root => NexusReadResponse.ScopedVersion(root, requestedScoped), cancellationToken).ConfigureAwait(false);
                if (exact.VersionUuid != requestedVersion)
                    return InvalidShape();
                requestedFile = exact.ModFileUuid;
            }

            // Step 2: GET /v3/mods/{globalModId}/files
            var filesRes = await GetAsync(NexusApiRead.V3ModFiles, $"/mods/{globalModId}/files", opaque: globalModId).ConfigureAwait(false);
            if (filesRes.Failure != null) return NexusModernRequirementResult.Failed(filesRes.Failure);
            using var filesDoc = filesRes.Doc;
            if (filesDoc == null || !filesDoc.RootElement.TryGetProperty("data", out var filesData))
            {
                return NexusModernRequirementResult.Failed(new(
                    NexusRequirementFailureKind.InvalidJson,
                    $"Failed to retrieve ModFiles for global mod ID {globalModId}."));
            }

            var modFiles = filesData.GetProperty("mod_files");
            NexusReadResponse.RequireComplete(filesDoc.RootElement, modFiles.GetArrayLength());
            NexusReadResponse.RequireComplete(filesData, modFiles.GetArrayLength());
            var activeFiles = new List<JsonElement>();
            foreach (var mf in modFiles.EnumerateArray())
            {
                if (mf.TryGetProperty("is_active", out var isActive) && isActive.GetBoolean() &&
                    (requestedFile is null || mf.GetProperty("id").GetString() == requestedFile))
                {
                    activeFiles.Add(mf);
                }
            }

            if (activeFiles.Count == 0)
            {
                return NexusModernRequirementResult.Ambiguous("No active ModFiles found.");
            }
            if (activeFiles.Count > 1)
            {
                return NexusModernRequirementResult.Ambiguous($"Multiple active ModFiles found ({activeFiles.Count}).");
            }

            var activeFileId = activeFiles[0].GetProperty("id").GetString();
            if (!NexusAuthorizedReadTransport.ValidOpaqueId(activeFileId))
                return InvalidShape();

            // Step 3: GET /v3/mod-files/{activeFileId}/versions
            var versionsRes = await GetAsync(NexusApiRead.Versions, $"/mod-files/{activeFileId}/versions", opaque: activeFileId).ConfigureAwait(false);
            if (versionsRes.Failure != null) return NexusModernRequirementResult.Failed(versionsRes.Failure);
            using var versionsDoc = versionsRes.Doc;
            if (versionsDoc == null || !versionsDoc.RootElement.TryGetProperty("data", out var versionsData))
            {
                return NexusModernRequirementResult.Failed(new(
                    NexusRequirementFailureKind.InvalidJson,
                    $"Failed to retrieve versions for ModFile {activeFileId}."));
            }

            // Official OpenAPI ModFileWithAggregates.is_active defines active categories as
            // exactly: main, update, optional, miscellaneous.
            // Positive whitelist / fail-closed: a version is an applicable current source
            // candidate ONLY when its category explicitly matches one of these four values.
            // Null, missing, unrecognized, or future category values are NOT active.
            var versions = versionsData.GetProperty("versions");
            NexusReadResponse.RequireComplete(versionsDoc.RootElement, versions.GetArrayLength());
            NexusReadResponse.RequireComplete(versionsData, versions.GetArrayLength());
            var applicableVersions = new List<JsonElement>();
            foreach (var v in versions.EnumerateArray())
            {
                var category = v.TryGetProperty("category", out var c) ? c.GetString() : null;
                if (requestedVersion is not null)
                {
                    if (category == "main" && v.GetProperty("id").GetString() == requestedVersion &&
                        TryReadId(v, "game_scoped_id", out var scoped) && scoped == requestedScoped &&
                        v.GetProperty("file").GetProperty("id").GetString() == activeFileId)
                        applicableVersions.Add(v);
                    continue;
                }
                if (string.Equals(category, "main", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(category, "update", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(category, "optional", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(category, "miscellaneous", StringComparison.OrdinalIgnoreCase))
                {
                    applicableVersions.Add(v);
                }
            }

            if (applicableVersions.Count == 0)
            {
                return NexusModernRequirementResult.Ambiguous("No applicable published versions found.");
            }
            if (applicableVersions.Count > 1)
            {
                return NexusModernRequirementResult.Ambiguous($"Multiple applicable published versions found ({applicableVersions.Count}).");
            }

            var versionId = applicableVersions[0].GetProperty("id").GetString() ??
                applicableVersions[0].GetProperty("id").GetRawText();
            if (!NexusAuthorizedReadTransport.ValidOpaqueId(versionId))
            {
                return NexusModernRequirementResult.Failed(new(
                    NexusRequirementFailureKind.InvalidJson,
                    "Failed to parse version ID."));
            }

            return await ReadRangesAsync(versionId!, ReadAdultContent(modData), null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return NexusModernRequirementResult.Failed(new(NexusRequirementFailureKind.Cancelled, "Operation cancelled."));
        }
        catch (OperationCanceledException)
        {
            return NexusModernRequirementResult.Failed(new(NexusRequirementFailureKind.Cancelled, "Nexus authorization changed."));
        }
        catch (NexusApiReadException failure) { return NexusModernRequirementResult.Failed(ReadFailure(failure)); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        { return InvalidShape(); }
        catch (Exception)
        { return NexusModernRequirementResult.Failed(new(NexusRequirementFailureKind.Transport, "Nexus file requirements are unavailable.")); }

        async Task<NexusModernRequirementResult> ReadLegacyAsync(NexusAuthorizedReadTransport.Operation operation,
            NexusProtectedFileAccess access)
        {
            var query = await new NexusGraphQlRequirementClient(_client)
                .GetProtectedLegacyAsync(mod, operation, cancellationToken).ConfigureAwait(false);
            if (!query.IsComplete || query.Snapshot is not { } snapshot || query.LegacyModRequirementsEnabled != true)
                return NexusModernRequirementResult.Failed(query.Failure ??
                    new(NexusRequirementFailureKind.InvalidJson, "Nexus legacy requirements were not confirmed."));
            await access.RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
            return NexusModernRequirementResult.ProtectedLegacy(new(snapshot.Owner, snapshot.Edges.Select(
                edge => edge with { SourceAdultContent = NexusAdultContentClassification.Adult }))) with
                { ProtectedAccess = access.Revocation };
        }

        async Task<NexusModernRequirementResult> ReadRangesAsync(string versionId,
            NexusAdultContentClassification sourceClassification, NexusProtectedFileAccess? access)
        {
            // Step 4: GET /v3/mod-file-versions/{versionId}/dependencies/ranges
            var depRes = access is null
                ? await GetAsync(NexusApiRead.V3DependencyRanges,
                    $"/mod-file-versions/{versionId}/dependencies/ranges", opaque: versionId).ConfigureAwait(false)
                : new HttpDocResult(await read!.ForResource(mod.ModId, access.Revocation).ReadAsync(
                    NexusApiRead.V3DependencyRanges, 0, 0, versionId, root => JsonDocument.Parse(root.GetRawText()),
                    cancellationToken).ConfigureAwait(false), null);
            if (depRes.Failure != null) return NexusModernRequirementResult.Failed(depRes.Failure);
            using var depDoc = depRes.Doc;
            if (depDoc == null || !depDoc.RootElement.TryGetProperty("dependency_definitions", out var definitions))
            {
                return NexusModernRequirementResult.Failed(new(
                    NexusRequirementFailureKind.InvalidJson,
                    $"Failed to retrieve dependency ranges for version {versionId}."));
            }

            var rawCount = definitions.GetArrayLength();
            NexusReadResponse.RequireComplete(depDoc.RootElement, rawCount);
            if (access is not null)
            {
                _ = NexusProtectedFileResponse.ReadDependencyTargets(depDoc.RootElement, mod.ModId);
                await access.RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
            }

            if (rawCount == 0)
            {
                var emptySnapshot = new NexusRequirementSnapshot(
                    new NexusRequirementSnapshotOwner(mod, NexusRequirementTraversal.ForwardRequirements),
                    []);
                return NexusModernRequirementResult.Complete(emptySnapshot, versionId) with { ProtectedAccess = access?.Revocation ?? default };
            }

            var edges = new List<NexusModRequirementEdge>();
            var seenLogicalMods = new HashSet<NexusModIdentity>();
            var observedContent = new Dictionary<NexusModIdentity, NexusAdultContentClassification>();

            foreach (var dep in definitions.EnumerateArray())
            {
                var defId = dep.TryGetProperty("id", out var idElem) ? (idElem.GetString() ?? idElem.GetRawText()) : null;
                if (!dep.TryGetProperty("ranges", out var rangesElem) || rangesElem.ValueKind != JsonValueKind.Array)
                {
                    return NexusModernRequirementResult.Failed(new(
                        NexusRequirementFailureKind.InvalidJson,
                        $"Dependency definition '{defId}' is missing a valid ranges array."));
                }

                if (rangesElem.GetArrayLength() == 0)
                {
                    return NexusModernRequirementResult.Failed(new(
                        NexusRequirementFailureKind.InvalidJson,
                        $"Dependency definition '{defId}' contains zero ranges."));
                }

                var defTargetMods = new HashSet<NexusModIdentity>();
                NexusModRequirementTarget? resolvedTarget = null;

                foreach (var range in rangesElem.EnumerateArray())
                {
                    if (!range.TryGetProperty("target_mod_file", out var targetModFile) ||
                        targetModFile.ValueKind != JsonValueKind.Object ||
                        !targetModFile.TryGetProperty("mod", out var targetMod) ||
                        targetMod.ValueKind != JsonValueKind.Object)
                    {
                        return NexusModernRequirementResult.Failed(new(
                            NexusRequirementFailureKind.InvalidJson,
                            $"Dependency definition '{defId}' range is missing target_mod_file.mod."));
                    }

                    if (!targetMod.TryGetProperty("game_scoped_id", out var scopedIdElem))
                    {
                        return NexusModernRequirementResult.Failed(new(
                            NexusRequirementFailureKind.InvalidJson,
                            $"Dependency definition '{defId}' range target mod is missing game_scoped_id."));
                    }
                    var scopedIdStr = scopedIdElem.GetString() ?? scopedIdElem.GetRawText();
                    if (!long.TryParse(scopedIdStr, out var targetModId) || targetModId <= 0)
                    {
                        return NexusModernRequirementResult.Failed(new(
                            NexusRequirementFailureKind.InvalidJson,
                            $"Dependency definition '{defId}' range target mod contains invalid game_scoped_id '{scopedIdStr}'."));
                    }

                    long targetGameId = 0;
                    string? targetDomain = null;
                    if (targetMod.TryGetProperty("game", out var gameElem) && gameElem.ValueKind == JsonValueKind.Object)
                    {
                        if (gameElem.TryGetProperty("id", out var gIdElem))
                        {
                            var gIdStr = gIdElem.GetString() ?? gIdElem.GetRawText();
                            long.TryParse(gIdStr, out targetGameId);
                        }
                        if (gameElem.TryGetProperty("domain_name", out var dElem))
                        {
                            targetDomain = dElem.GetString();
                        }
                    }
                    else if (targetMod.TryGetProperty("game_id", out var directGameIdElem))
                    {
                        var gIdStr = directGameIdElem.GetString() ?? directGameIdElem.GetRawText();
                        long.TryParse(gIdStr, out targetGameId);
                    }

                    if (targetGameId <= 0)
                    {
                        return NexusModernRequirementResult.Failed(new(
                            NexusRequirementFailureKind.InvalidJson,
                            $"Dependency definition '{defId}' range target mod contains invalid or missing GameId."));
                    }

                    var targetIdentity = new NexusModIdentity(targetGameId, targetModId);
                    defTargetMods.Add(targetIdentity);
                    if (read is not null)
                    {
                        if ((targetGameId == NexusAuthorizedReadTransport.GameId &&
                             !string.Equals(targetDomain, gameDomain, StringComparison.Ordinal)) ||
                            (targetGameId != NexusAuthorizedReadTransport.GameId &&
                             string.Equals(targetDomain, gameDomain, StringComparison.OrdinalIgnoreCase)))
                            return InvalidShape();
                        var newer = ReadAdultContent(targetMod);
                        observedContent.TryGetValue(targetIdentity, out var observed);
                        observedContent[targetIdentity] = observed == NexusAdultContentClassification.Adult
                            ? observed : newer == NexusAdultContentClassification.Unknown ? observed : newer;
                    }

                    if (resolvedTarget == null)
                    {
                        var targetModName = targetMod.TryGetProperty("name", out var nameElem) ? nameElem.GetString() : null;
                        var domainForUrl = read is not null
                            ? (targetGameId == NexusAuthorizedReadTransport.GameId ? gameDomain : null)
                            : !string.IsNullOrWhiteSpace(targetDomain)
                            ? targetDomain
                            : (TryGetGameDomain(targetGameId, out var knownDomain) ? knownDomain : null);

                        string? targetUrl = null;
                        Uri? targetUri = null;
                        if (!string.IsNullOrWhiteSpace(domainForUrl))
                        {
                            targetUrl = $"https://www.nexusmods.com/{domainForUrl}/mods/{targetModId}";
                            Uri.TryCreate(targetUrl, UriKind.Absolute, out targetUri);
                        }

                        resolvedTarget = new NexusModRequirementTarget(targetIdentity, targetModName, targetUrl, targetUri);
                    }
                }

                if (defTargetMods.Count == 0)
                {
                    return NexusModernRequirementResult.Failed(new(
                        NexusRequirementFailureKind.InvalidJson,
                        $"Dependency definition '{defId}' could not resolve any target mod identity."));
                }

                if (defTargetMods.Count > 1)
                {
                    return NexusModernRequirementResult.Failed(new(
                        NexusRequirementFailureKind.InvalidJson,
                        $"Dependency definition '{defId}' resolves to multiple distinct logical target mods ({defTargetMods.Count}), which is unsupported."));
                }

                if (seenLogicalMods.Add(resolvedTarget!.Identity))
                {
                    edges.Add(new NexusModRequirementEdge(
                        mod,
                        resolvedTarget,
                        SourceMetadata: null,
                        ProviderRequirementId: defId,
                        Notes: null,
                        ObservedThrough: NexusRequirementTraversal.ForwardRequirements));
                }
            }

            var snapshot = new NexusRequirementSnapshot(
                new NexusRequirementSnapshotOwner(mod, NexusRequirementTraversal.ForwardRequirements),
                read is null ? edges : edges.Select(edge => edge with
                {
                    SourceAdultContent = sourceClassification,
                    TargetAdultContent = observedContent[((NexusModRequirementTarget)edge.Target).Identity]
                }));
            return NexusModernRequirementResult.Complete(snapshot, versionId) with { ProtectedAccess = access?.Revocation ?? default };
        }
        async Task<HttpDocResult> GetAsync(NexusApiRead route, string anonymousPath, long id = 0, string? opaque = null)
        {
            if (read is null)
                return await GetV3DocAsync(anonymousPath, cancellationToken).ConfigureAwait(false);
            var document = await read.ReadAsync(route, id, 0, opaque,
                root => JsonDocument.Parse(root.GetRawText()), cancellationToken).ConfigureAwait(false);
            return new(document, null);
        }
    }

    private static NexusAdultContentClassification ReadAdultContent(JsonElement mod) =>
        mod.TryGetProperty("adult_content", out var adult) ? adult.ValueKind switch
        {
            JsonValueKind.True => NexusAdultContentClassification.Adult,
            JsonValueKind.False => NexusAdultContentClassification.NonAdult,
            _ => NexusAdultContentClassification.Unknown
        } : NexusAdultContentClassification.Unknown;

    private static bool MatchesMod(JsonElement data, NexusModIdentity mod, string domain)
    {
        if (!TryReadId(data, "game_scoped_id", out var modId) || modId != mod.ModId ||
            !TryReadId(data, "game_id", out var gameId) || gameId != mod.GameId)
            return false;
        return !data.TryGetProperty("game", out var game) ||
            (TryReadId(game, "id", out var nestedId) && nestedId == mod.GameId &&
             game.GetProperty("domain_name").GetString() == domain);
    }

    private static bool TryReadId(JsonElement parent, string name, out long id)
    {
        id = 0;
        return parent.TryGetProperty(name, out var value) &&
            long.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(),
                NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    private static NexusModernRequirementResult InvalidShape() => NexusModernRequirementResult.Failed(
        new(NexusRequirementFailureKind.InvalidJson, "Nexus file requirement identity or response could not be verified."));

    private static NexusModernRequirementResult ProtectedFileRequirementsUnavailable() =>
        NexusModernRequirementResult.Failed(new(NexusRequirementFailureKind.Http,
            "Protected file requirements need a current account.", HttpStatusCode.Forbidden));

    private static NexusRequirementFailure ReadFailure(NexusApiReadException failure) => new(
        failure.StatusCode is not null ? NexusRequirementFailureKind.Http :
        failure.Reason == NexusApiReadFailure.InvalidResponse ? NexusRequirementFailureKind.InvalidJson : NexusRequirementFailureKind.Transport,
        failure.Message, failure.StatusCode);

    private sealed record HttpDocResult(JsonDocument? Doc, NexusRequirementFailure? Failure);

    private async Task<HttpDocResult> GetV3DocAsync(
        string relativePath,
        CancellationToken cancellationToken)
    {
        var url = $"{_baseUrl}{relativePath}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        NexusClientIdentity.ApplyHeaders(request);

        using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new(null, new NexusRequirementFailure(NexusRequirementFailureKind.Http, $"Nexus V3 returned HTTP {(int)response.StatusCode} ({response.StatusCode}).", response.StatusCode));
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new(doc, null);
        }
        catch (JsonException ex)
        {
            return new(null, new NexusRequirementFailure(NexusRequirementFailureKind.InvalidJson, $"Invalid JSON received from Nexus V3: {ex.Message}"));
        }
    }

    private static bool TryGetGameDomain(long gameId, out string domain)
    {
        if (gameId == 3333)
        {
            domain = "cyberpunk2077";
            return true;
        }

        domain = string.Empty;
        return false;
    }
}

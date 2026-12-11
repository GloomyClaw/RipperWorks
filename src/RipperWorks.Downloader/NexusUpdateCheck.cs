using System.Collections.Concurrent;
using RipperWorks.Core;

namespace RipperWorks.Downloader;

public sealed class NexusModUpdateCheckClient(
    INexusUpdateApiClient api)
    : INexusModUpdateCheckClient
{
    public async Task<IReadOnlyDictionary<long, NexusModUpdateCheckResult>>
        CheckModAsync(
            string gameDomain,
            long modId,
            IReadOnlyCollection<long> numericFileIds,
            CancellationToken cancellationToken = default) =>
        (await CheckScopedAsync(gameDomain, modId, numericFileIds, cancellationToken).ConfigureAwait(false)).Results;

    internal async Task<(IReadOnlyDictionary<long, NexusModUpdateCheckResult> Results, CancellationToken Session)>
        CheckScopedAsync(string gameDomain, long modId, IReadOnlyCollection<long> numericFileIds, CancellationToken cancellationToken)
    {
        var read = api is NexusApiClient real
            ? await real.BeginOperationAsync(gameDomain, cancellationToken) : api;
        var (ordinaryIds, access) = read is NexusApiClient authorized
            ? await authorized.OpenUpdateAsync(gameDomain, modId, cancellationToken)
            : (await read.GetModFileIdsAsync(gameDomain, modId, cancellationToken), null);
        var results = new Dictionary<long, NexusModUpdateCheckResult>();
        foreach (var numericFileId in numericFileIds.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (access is not null)
            {
                var lineage = await access.ReadUpdateLineageAsync(numericFileId, cancellationToken);
                if (lineage is not { } exact)
                    results[numericFileId] = CurrentUnavailable();
                else if (exact.Lineage.Count == 1 && !exact.CompleteSingleton)
                    results[numericFileId] = ManualReview("Nexus did not return a complete, independently matched file lineage.");
                else
                {
                    var result = NexusUpdateClassifier.SelectCandidate(exact.Version, exact.Lineage);
                    if (result.Status == NexusUpdateCheckStatus.UpdateAvailable && result.LatestFileInSameChain is { } latest)
                    {
                        var verified = await access.ReadExactAsync(latest.NumericFileId, cancellationToken);
                        if (verified.Version != latest)
                            throw NexusAuthorizedReadTransport.Invalid();
                    }
                    results[numericFileId] = result;
                }
                continue;
            }
            if (ordinaryIds?.Contains(numericFileId) != true)
            {
                results[numericFileId] = CurrentUnavailable();
                continue;
            }

            var (current, activeCategory) = read is NexusApiClient authorizedVersion
                ? await authorizedVersion.ReadScopedUpdateVersionAsync(gameDomain, numericFileId, cancellationToken)
                : (await read.GetFileVersionByGameScopedIdAsync(gameDomain, numericFileId, cancellationToken), null);
            if (current is null)
            {
                results[numericFileId] = ManualReview(
                    "Числовой file_id найден у мода, но Nexus не вернул " +
                    "официальное соответствие UUID файловой цепочки.");
                continue;
            }

            var chain = (await read.GetFileVersionsAsync(
                    current.ModFileUuid,
                    cancellationToken))
                .Where(value => string.Equals(
                    value.ModFileUuid,
                    current.ModFileUuid,
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(value => value.Position)
                .ToArray();
            var currentInChain = chain.FirstOrDefault(value =>
                string.Equals(
                    value.VersionUuid,
                    current.VersionUuid,
                    StringComparison.OrdinalIgnoreCase) &&
                value.NumericFileId == numericFileId);
            if (currentInChain is null)
            {
                results[numericFileId] = CurrentUnavailable();
                continue;
            }

            if (read is NexusApiClient ordinary && ((chain.Length == 1 &&
                    (activeCategory is null || current.Position != currentInChain.Position ||
                     !await ordinary.ProveOrdinarySingletonAsync(gameDomain, modId, current.ModFileUuid, cancellationToken))) ||
                    chain.Any(value => ordinaryIds?.Contains(value.NumericFileId) != true) ||
                    !string.Equals(current.Version, currentInChain.Version, StringComparison.Ordinal)))
            {
                results[numericFileId] = ManualReview(
                    "Nexus did not return a complete, independently matched file lineage.");
                continue;
            }
            results[numericFileId] = NexusUpdateClassifier.SelectCandidate(
                currentInChain,
                chain);
        }
        if (access is not null)
            await access.RequireCurrentAsync(cancellationToken);
        return (results, access?.Revocation.CanBeCanceled == true ? access.Revocation : access?.Session ?? default);
    }

    private static NexusModUpdateCheckResult CurrentUnavailable() =>
        new(
            NexusUpdateCheckStatus.CurrentFileUnavailable,
            null,
            null,
            false,
            false,
            true,
            "Текущий файл недоступен в официальном списке Nexus.");

    private static NexusModUpdateCheckResult ManualReview(
        string message,
        NexusUpdateFileVersion? current = null) =>
        new(
            NexusUpdateCheckStatus.ManualReviewRequired,
            current,
            null,
            false,
            true,
            false,
            message);
}

public sealed class NexusModUpdateCheckService(
    IDownloaderRepository repository,
    INexusModUpdateCheckClient client)
    : INexusModUpdateCheckService
{
    public async Task<NexusModUpdateCheckResult> CheckEntryAsync(
        Guid entryId,
        CancellationToken cancellationToken = default)
    {
        var entry = await RunDatabaseAsync(
            () => repository.LoadEntryAsync(
                entryId,
                cancellationToken),
            cancellationToken).ConfigureAwait(false) ??
            throw new InvalidOperationException(
                "Запись Downloader не найдена.");
        if (entry.Source != DownloaderSource.Nexus ||
            entry.NexusModId is null ||
            string.IsNullOrWhiteSpace(entry.GameDomain))
        {
            throw new InvalidOperationException(
                "Проверка доступна только для записи Nexus с mod_id.");
        }
        if (entry.NexusFileId is null)
        {
            var missing = MissingIdentity();
            await ApplyAndSaveAsync(entry, missing, cancellationToken);
            return missing;
        }

        entry.UpdateCheckStatus = NexusUpdateCheckStatus.Checking;
        NexusModUpdateCheckResult result;
        CancellationToken session = default;
        try
        {
            var (values, generation) = await CheckScopedAsync(
                entry.GameDomain,
                entry.NexusModId.Value,
                [entry.NexusFileId.Value],
                cancellationToken);
            session = generation;
            result = values.TryGetValue(
                    entry.NexusFileId.Value,
                    out var value)
                ? value
                : ManualReviewNoResult();
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            result = ApiError(exception.Message);
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session);
        try { await ApplyAndSaveAsync(entry, result, lifetime.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && session.IsCancellationRequested)
        {
            result = ApiError(NexusAuthenticatedFeatureAvailability.UnavailableMessage);
            await ApplyAndSaveAsync(entry, result, cancellationToken);
        }
        return result;
    }

    public async Task<NexusModUpdateCheckSummary> CheckAllAsync(
        IProgress<NexusModUpdateCheckProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var entries = (await RunDatabaseAsync(
                () => repository.LoadEntriesAsync(cancellationToken),
                cancellationToken)
            .ConfigureAwait(false))
            .Where(entry =>
                entry.Source == DownloaderSource.Nexus &&
                entry.NexusModId is not null)
            .ToArray();
        var total = entries.Length;
        var completed = 0;
        var updatesFound = 0;
        var authenticationFailed = 0;
        var completedStatuses =
            new ConcurrentBag<NexusUpdateCheckStatus>();

        void ReportCompleted(DownloaderEntry entry)
        {
            completedStatuses.Add(entry.UpdateCheckStatus);
            if (entry.UpdateCheckStatus ==
                NexusUpdateCheckStatus.UpdateAvailable)
            {
                Interlocked.Increment(ref updatesFound);
            }
            var completedNow = Interlocked.Increment(ref completed);
            progress?.Report(new(
                completedNow,
                total,
                entry,
                Volatile.Read(ref updatesFound)));
        }

        void ReportState(DownloaderEntry entry) =>
            progress?.Report(new(
                Volatile.Read(ref completed),
                total,
                entry,
                Volatile.Read(ref updatesFound)));

        foreach (var entry in entries.Where(entry =>
                     entry.NexusFileId is null ||
                     string.IsNullOrWhiteSpace(entry.GameDomain)))
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            await ApplyAndSaveAsync(
                entry,
                MissingIdentity(),
                cancellationToken);
            ReportCompleted(entry);
        }

        var groups = entries
            .Where(entry =>
                entry.NexusFileId is not null &&
                !string.IsNullOrWhiteSpace(entry.GameDomain))
            .GroupBy(
                entry => new ModKey(
                    entry.GameDomain.Trim().ToLowerInvariant(),
                    entry.NexusModId!.Value))
            .ToArray();
        using var networkGate = new SemaphoreSlim(3, 3);

        async Task CheckGroupAsync(
            IGrouping<ModKey, DownloaderEntry> group)
        {
            var groupEntries = group.ToArray();
            var previous = groupEntries.ToDictionary(
                entry => entry.Id,
                entry => entry.UpdateCheckStatus);
            var saved = new HashSet<Guid>();
            var checkingReported = false;
            try
            {
                await networkGate.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                IReadOnlyDictionary<long, NexusModUpdateCheckResult>
                    results;
                CancellationToken session;
                try
                {
                    foreach (var entry in groupEntries)
                    {
                        entry.UpdateCheckStatus =
                            NexusUpdateCheckStatus.Checking;
                        ReportState(entry);
                    }
                    checkingReported = true;
                    (results, session) = await CheckScopedAsync(
                            group.Key.GameDomain,
                            group.Key.ModId,
                            groupEntries
                                .Select(entry =>
                                    entry.NexusFileId!.Value)
                                .Distinct()
                                .ToArray(),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    networkGate.Release();
                }

                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session);
                foreach (var entry in groupEntries)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    var result = results.TryGetValue(
                            entry.NexusFileId!.Value,
                            out var value)
                        ? value
                        : ManualReviewNoResult();
                    await ApplyAndSaveAsync(
                            entry,
                            result,
                            lifetime.Token)
                        .ConfigureAwait(false);
                    saved.Add(entry.Id);
                    ReportCompleted(entry);
                }
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                if (checkingReported)
                {
                    foreach (var entry in groupEntries.Where(
                                 entry => !saved.Contains(entry.Id)))
                    {
                        entry.UpdateCheckStatus = previous[entry.Id];
                        ReportState(entry);
                    }
                }
                throw;
            }
            catch (Exception exception)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    if (checkingReported)
                    {
                        foreach (var entry in groupEntries.Where(
                                     entry => !saved.Contains(entry.Id)))
                        {
                            entry.UpdateCheckStatus =
                                previous[entry.Id];
                            ReportState(entry);
                        }
                    }
                    throw new OperationCanceledException(
                        cancellationToken);
                }
                if (exception is NexusAuthenticatedFeatureUnavailableException)
                {
                    Interlocked.Exchange(
                        ref authenticationFailed,
                        1);
                }
                var message =
                    exception is NexusAuthenticatedFeatureUnavailableException or OperationCanceledException
                        ? NexusAuthenticatedFeatureAvailability.UnavailableMessage
                        : exception.Message;
                foreach (var entry in groupEntries.Where(
                             entry => !saved.Contains(entry.Id)))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        if (checkingReported)
                        {
                            entry.UpdateCheckStatus =
                                previous[entry.Id];
                            ReportState(entry);
                        }
                        throw new OperationCanceledException(
                            cancellationToken);
                    }
                    await ApplyAndSaveAsync(
                            entry,
                            ApiError(message),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    saved.Add(entry.Id);
                    ReportCompleted(entry);
                }
            }
        }

        try
        {
            await Task.WhenAll(groups.Select(CheckGroupAsync))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // Completed records stay persisted; active incomplete records
            // restore their previous status in the worker above.
        }

        return new(
            Volatile.Read(ref completed),
            completedStatuses.Count(status =>
                status is NexusUpdateCheckStatus.UpToDate or
                    NexusUpdateCheckStatus.OlderVersion),
            completedStatuses.Count(status =>
                status ==
                NexusUpdateCheckStatus.UpdateAvailable),
            completedStatuses.Count(status =>
                status is
                    NexusUpdateCheckStatus.ManualReviewRequired or
                    NexusUpdateCheckStatus.CurrentFileUnavailable or
                    NexusUpdateCheckStatus.DifferentComponent or
                    NexusUpdateCheckStatus.UnknownComparison),
            completedStatuses.Count(status =>
                status ==
                NexusUpdateCheckStatus.MissingIdentity),
            completedStatuses.Count(status =>
                status == NexusUpdateCheckStatus.ApiError),
            cancellationToken.IsCancellationRequested,
            Volatile.Read(ref authenticationFailed) != 0);
    }

    private async Task<(IReadOnlyDictionary<long, NexusModUpdateCheckResult>, CancellationToken)> CheckScopedAsync(
        string domain, long modId, IReadOnlyCollection<long> ids, CancellationToken ct) =>
        client is NexusModUpdateCheckClient product
            ? await product.CheckScopedAsync(domain, modId, ids, ct).ConfigureAwait(false)
            : (await client.CheckModAsync(domain, modId, ids, ct).ConfigureAwait(false), default);

    private async Task ApplyAndSaveAsync(
        DownloaderEntry entry,
        NexusModUpdateCheckResult result,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        entry.UpdateCheckStatus = result.Status;
        if (result.CurrentFile is not null)
            entry.NexusFileUuid = result.CurrentFile.VersionUuid;
        entry.AvailableVersion =
            result.Status == NexusUpdateCheckStatus.UpdateAvailable
                ? result.LatestFileInSameChain?.Version ?? string.Empty
                : string.Empty;
        entry.AvailableFileId =
            result.Status == NexusUpdateCheckStatus.UpdateAvailable
                ? result.LatestFileInSameChain?.NumericFileId
                : null;
        entry.AvailableFileUuid =
            result.Status == NexusUpdateCheckStatus.UpdateAvailable
                ? result.LatestFileInSameChain?.VersionUuid ?? string.Empty
                : string.Empty;
        entry.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
        entry.UpdateCheckMessage = result.Message;
        await RunDatabaseAsync(
                () => repository is DownloaderRepository durable
                    ? durable.SaveNexusUpdateResultAsync(entry, cancellationToken)
                    : repository.SaveEntryAsync(entry, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static Task RunDatabaseAsync(
        Func<Task> operation,
        CancellationToken cancellationToken) =>
        Task.Run(operation, cancellationToken);

    private static Task<T> RunDatabaseAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken) =>
        Task.Run(operation, cancellationToken);

    private static NexusModUpdateCheckResult MissingIdentity() =>
        new(
            NexusUpdateCheckStatus.MissingIdentity,
            null,
            null,
            false,
            false,
            false,
            "Недостаточно данных: файл ещё не выбран.");

    private static NexusModUpdateCheckResult ManualReviewNoResult() =>
        new(
            NexusUpdateCheckStatus.ManualReviewRequired,
            null,
            null,
            false,
            true,
            false,
            "Nexus не вернул однозначный результат для текущего файла.");

    private static NexusModUpdateCheckResult ApiError(string message) =>
        new(
            NexusUpdateCheckStatus.ApiError,
            null,
            null,
            false,
            false,
            false,
            message);

    private sealed record ModKey(string GameDomain, long ModId);
}

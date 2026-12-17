namespace RipperWorks.App.Services.AppUpdates;

internal sealed class AppUpdateCoordinator : IAsyncDisposable
{
    private readonly GitHubReleaseClient _client;
    private readonly AppUpdatePreferencesStore _store;
    private readonly TimeProvider _clock;
    private readonly Version? _installed;
    private readonly IDisposable? _ownedTransport;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _preferenceGate = new(1, 1);
    private Task<ReleaseCheckResult>? _checking;
    private bool _stopped;
    private AppUpdatePreferences _preferences = new();
#if RW_UPDATES_FULL
    private AppUpdateStager? _stager;

    internal void UseStager(AppUpdateStager stager) => _stager = stager;

    internal Task<StagedAppUpdate?> FindPreparedAsync(CancellationToken token) =>
        _stager is null || _installed is null ? Task.FromResult<StagedAppUpdate?>(null)
            : Task.Run(() => _stager.FindPreparedAsync(_installed, token), token);

    internal async Task<StagedAppUpdate> PrepareAsync(GitHubRelease release, IProgress<int> progress, CancellationToken token)
    {
        if (_stager is null || _installed is null)
            throw new InvalidOperationException("UpdateNotEnabled");
        var current = await RequireCurrentAsync(release.Version, release.Id, token).ConfigureAwait(false);
        if (release.Package != current.Package || release.Manifest != current.Manifest || release.Signature != current.Signature)
            throw new FreshReleaseException("AppUpdatesSelectionChanged");
        return await Task.Run(() => _stager.PrepareAsync(current, _installed, progress, token), token).ConfigureAwait(false);
    }

    internal async Task<GitHubRelease> RequireCurrentAsync(Version version, long id, CancellationToken token)
    {
        var fresh = await _client.CheckAsync(token, freshOrigin: true).ConfigureAwait(false);
        if (fresh.Issue != ReleaseCheckIssue.None)
            throw new FreshReleaseException($"AppUpdates{fresh.Issue}");
        if (fresh.Release is not { Immutable: true } release || release.Version != version || release.Id != id)
            throw new FreshReleaseException("AppUpdatesSelectionChanged");
        return release;
    }
#endif

    internal AppUpdateCoordinator(GitHubReleaseClient client, AppUpdatePreferencesStore store,
        TimeProvider clock, Version? installed, IDisposable? ownedTransport = null)
    {
        _client = client;
        _store = store;
        _clock = clock;
        _installed = installed;
        _ownedTransport = ownedTransport;
    }

    internal AppUpdatePreferences Preferences => Volatile.Read(ref _preferences);
    internal bool AutoCheckDue => Preferences.AutoCheck && (Preferences.LastSuccessUtc is not { } last ||
        last > _clock.GetUtcNow() || _clock.GetUtcNow() - last >= TimeSpan.FromDays(1));

    internal async Task InitializeAsync(CancellationToken token) =>
        Volatile.Write(ref _preferences, await Task.Run(() => _store.ReadAsync(token), token).ConfigureAwait(false));

    internal Task<ReleaseCheckResult> CheckAsync()
    {
        lock (_sync)
        {
            if (_stopped)
                return Task.FromCanceled<ReleaseCheckResult>(new CancellationToken(canceled: true));
            if (_checking is { IsCompleted: false })
                return _checking;
            return _checking = Task.Run(() => CheckCoreAsync(_lifetime.Token));
        }
    }

    internal bool CanNotify(GitHubRelease release)
    {
        var prefs = Preferences;
        return prefs.RemindVersion != release.Version.ToString() || prefs.RemindAfterUtc <= _clock.GetUtcNow() ||
            prefs.RemindAfterUtc is null;
    }

    internal Task SetAutoCheckAsync(bool value, CancellationToken ct) =>
        WritePreferencesAsync(prefs => prefs with { AutoCheck = value }, ct);

    internal Task RemindLaterAsync(GitHubRelease release, CancellationToken ct) => WritePreferencesAsync(
        prefs => prefs with { RemindVersion = release.Version.ToString(), RemindAfterUtc = _clock.GetUtcNow().AddDays(1) }, ct);

    internal void CancelPendingCheck() => _lifetime.Cancel();

    private async Task<ReleaseCheckResult> CheckCoreAsync(CancellationToken token)
    {
        if (_installed is null)
            return new(null, ReleaseCheckIssue.InvalidResponse);
        var result = await _client.CheckAsync(token).ConfigureAwait(false);
        if (result.Issue != ReleaseCheckIssue.None)
            return result;

        var checkedAt = _clock.GetUtcNow();
        try { await WritePreferencesAsync(prefs => prefs with { LastSuccessUtc = checkedAt }, token).ConfigureAwait(false); }
        catch (Exception ex) when (AppUpdatePreferencesStore.IsFileError(ex))
        {
            Volatile.Write(ref _preferences, Preferences with { LastSuccessUtc = checkedAt });
        }
        return result.Release is { } release && release.Version > _installed
            ? result : result with { Release = null };
    }

    private async Task WritePreferencesAsync(Func<AppUpdatePreferences, AppUpdatePreferences> mutate, CancellationToken token)
    {
        await _preferenceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var updated = mutate(Preferences);
            await Task.Run(() => _store.SaveAsync(updated, token), token).ConfigureAwait(false);
            Volatile.Write(ref _preferences, updated);
        }
        finally { _preferenceGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        lock (_sync)
        {
            if (_stopped)
                return;
            _stopped = true;
            _lifetime.Cancel();
            pending = _checking;
        }
        if (pending is not null)
        {
            try { await pending.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _ownedTransport?.Dispose();
        _lifetime.Dispose();
        _preferenceGate.Dispose();
    }
}

#if RW_UPDATES_FULL
internal sealed class FreshReleaseException(string statusKey) : Exception(statusKey)
{
    internal string StatusKey { get; } = statusKey;
}
#endif

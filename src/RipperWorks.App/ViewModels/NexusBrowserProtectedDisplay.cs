using System.Windows;
using System.Windows.Threading;
using RipperWorks.App.Services;
using RipperWorks.Core;
using RipperWorks.Downloader;

namespace RipperWorks.App.ViewModels;

// Presentation only: read-only metadata and file readiness settle separately.
internal sealed class NexusBrowserProtectedDisplay(Action rootRevoked) : IDisposable
{
    private readonly Dictionary<NexusBrowserRequirementItemViewModel, CancellationTokenRegistration> _rowWatches = [];
    private CancellationTokenRegistration _rootWatch;
    private CancellationTokenRegistration _requirementsWatch;
    private CancellationToken _requirementsScope;
    internal NexusModDisplaySnapshot? Root { get; private set; }
    internal bool HasRequirements => _rowWatches.Count > 0;

    internal void ShowRoot(NexusModDisplaySnapshot snapshot)
    {
        _rootWatch.Dispose();
        Root = snapshot;
        _rootWatch = Watch(snapshot.Revocation, () =>
        {
            if (Root?.Revocation == snapshot.Revocation)
                rootRevoked();
        });
    }

    internal void MarkFileReady(NexusModDisplaySnapshot snapshot)
    {
        if (ReferenceEquals(Root, snapshot) && snapshot.IsCurrent())
            Root = snapshot with { HasVerifiedFiles = true };
    }

    internal void WatchRequirementSource(CancellationToken scope, Action revoked)
    {
        _requirementsWatch.Dispose();
        _requirementsScope = scope;
        _requirementsWatch = Watch(scope, () =>
        {
            if (_requirementsScope == scope)
                revoked();
        });
    }

    internal async Task RefreshRequirementsAsync(NexusApiClient api,
        IReadOnlyList<NexusBrowserRequirementItemViewModel> rows, CancellationToken navigation, Func<bool> isCurrent)
    {
        var candidates = rows.Where(row => row.ContentAccess == NexusAdultContentAccess.AdultRestricted)
            .GroupBy(row => NexusGameIdentityBridge.GetEffectiveTargetIdentity(row.Edge.Target))
            .Where(group => group.Key.HasValue).ToArray();
        // Per-batch concurrency is bounded; there is no four-resource cutoff or shared time budget.
        foreach (var group in candidates.Chunk(4))
        {
            if (navigation.IsCancellationRequested || !isCurrent())
                return;
            await Task.WhenAll(group.Select(LoadAsync));
        }

        async Task LoadAsync(IGrouping<NexusModIdentity?, NexusBrowserRequirementItemViewModel> group)
        {
            var target = group.Key!.Value;
            if (!NexusGameIdentityBridge.TryGetGameDomain(target.GameId, out var domain))
                return;
            try
            {
                var snapshot = await api.GetModDisplayAsync(domain, target.ModId, navigation);
                if (!isCurrent() || navigation.IsCancellationRequested)
                    return;
                foreach (var row in group)
                {
                    if (!row.TryShowProtectedMetadata(snapshot))
                        continue;
                    if (_rowWatches.Remove(row, out var old))
                        old.Dispose();
                    _rowWatches.Add(row, Watch(snapshot.Revocation, row.ClearProtectedMetadata));
                }
            }
            catch (Exception failure) when (failure is NexusApiReadException or NexusAuthenticatedFeatureUnavailableException
                or OperationCanceledException)
            {
                // It is safe to retain a neutral dependency; unrelated resources continue.
            }
        }
    }

    internal static CancellationTokenRegistration Watch(CancellationToken scope, Action revoked)
    {
        if (!scope.CanBeCanceled)
            return default;
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.FromThread(Thread.CurrentThread);
        return scope.Register(() =>
        {
            if (dispatcher is null)
                return;
            if (!dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(revoked, DispatcherPriority.Send);
        });
    }

    internal void ClearRequirements(IEnumerable<NexusBrowserRequirementItemViewModel> rows)
    {
        _requirementsWatch.Dispose();
        _requirementsScope = default;
        foreach (var watch in _rowWatches.Values)
            watch.Dispose();
        _rowWatches.Clear();
        foreach (var row in rows)
            row.ClearProtectedMetadata();
    }

    internal void Clear(IEnumerable<NexusBrowserRequirementItemViewModel> rows)
    {
        _rootWatch.Dispose();
        Root = null;
        ClearRequirements(rows);
    }

    public void Dispose() => Clear([]);
}

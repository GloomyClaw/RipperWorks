using RipperWorks.App.Services;

namespace RipperWorks.App.ViewModels;

// Owns only the open card's subscriptions; the requirements service and OAuth session own the data.
internal sealed class LocalReverseRelationDisplay : IDisposable
{
    private readonly Dictionary<CancellationToken, CancellationTokenRegistration> _watches = [];

    internal void Observe(IEnumerable<NexusRequirementProjectedEdge> rows, Action revoked)
    {
        var tokens = rows.SelectMany(row => new[]
        {
            row.ReverseAuthorization?.Removed ?? default,
            row.ReverseAdultDisplay?.Revocation ?? default
        }).Where(token => token.CanBeCanceled).ToHashSet();
        foreach (var old in _watches.Keys.Where(token => !tokens.Contains(token)).ToArray())
        {
            _watches[old].Dispose();
            _watches.Remove(old);
        }
        foreach (var token in tokens)
        {
            if (!_watches.ContainsKey(token))
                _watches.Add(token, NexusBrowserProtectedDisplay.Watch(token, revoked));
        }
    }

    internal static NexusRequirementProjectedEdge[] Current(IEnumerable<NexusRequirementProjectedEdge> rows) =>
        rows.Where(row => row.ReverseAuthorization?.IsCurrent != false)
            .Select(row => row.ReverseAdultDisplay?.IsCurrent() == false
                ? row with
                {
                    ContentAccess = NexusAdultContentAccess.AdultRestricted,
                    ReverseAdultDisplay = null
                }
                : row).ToArray();

    internal static bool IsCurrent(NexusRequirementProjectedEdge row) =>
        row.ReverseAuthorization?.IsCurrent != false && row.ReverseAdultDisplay?.IsCurrent() != false;

    public void Dispose()
    {
        foreach (var registration in _watches.Values)
            registration.Dispose();
        _watches.Clear();
    }
}

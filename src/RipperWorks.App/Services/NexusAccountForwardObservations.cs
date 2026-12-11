using RipperWorks.Downloader;

namespace RipperWorks.App.Services;

// An index of confirmed forward edges for the current OAuth session, not a Catalog snapshot.
internal sealed class NexusAccountForwardObservations : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<NexusModIdentity, SourceObservation> _sources = [];
    private readonly Dictionary<NexusModIdentity, Dictionary<NexusModIdentity, Incoming>> _targets = [];
    // Classification is not a permission or an account-filtered relation. A stricter observation
    // must not turn a stale public "non-adult" label back on when the OAuth display grant is lost.
    private readonly HashSet<NexusModIdentity> _knownAdult = [];
    private bool _disposed;

    internal void Replace(NexusRequirementSnapshot snapshot, CancellationToken session, CancellationToken access)
    {
        var source = snapshot.Owner.QueriedMod;
        if (!session.CanBeCanceled || session.IsCancellationRequested || access.IsCancellationRequested ||
            source.ModId <= 0 || !NexusGameIdentityBridge.TryGetGameDomain(source.GameId, out _))
            return;

        var edges = new Dictionary<NexusModIdentity, NexusModRequirementEdge>();
        foreach (var edge in snapshot.Edges)
        {
            if (edge.Source != source || edge.ObservedThrough != NexusRequirementTraversal.ForwardRequirements ||
                edge.Target is not NexusModRequirementTarget { Identity: var target } ||
                target == source || target.ModId <= 0 ||
                !NexusGameIdentityBridge.TryGetGameDomain(target.GameId, out _))
                continue;

            // Reverse membership needs exact identities and source classification, not account payloads.
            edges.TryAdd(target, edge with
            {
                Target = new NexusModRequirementTarget(target, null, null, null),
                SourceMetadata = null,
                Notes = null,
                ProviderRequirementId = null
            });
        }

        lock (_gate)
        {
            if (_disposed || session.IsCancellationRequested || access.IsCancellationRequested)
                return;
            if (edges.Values.Any(edge => edge.SourceAdultContent == NexusAdultContentClassification.Adult))
                _knownAdult.Add(source);
            if (_sources.TryGetValue(source, out var previous))
            {
                if (edges.Count > 0 && previous.Session == session && previous.Access == access)
                {
                    ReplaceTargetsLocked(source, previous, edges);
                    return;
                }
                RemoveLocked(source, previous);
            }
            if (edges.Count == 0)
                return;

            var observation = new SourceObservation(session, access);
            void Revoke()
            {
                lock (_gate)
                {
                    if (_sources.TryGetValue(source, out var current) && ReferenceEquals(current, observation))
                        RemoveLocked(source, current);
                }
            }

            observation.SessionWatch = session.Register(Revoke);
            observation.AccessWatch = access.Register(Revoke);
            if (session.IsCancellationRequested || access.IsCancellationRequested)
            {
                observation.Unregister();
                return;
            }
            _sources.Add(source, observation);
            ReplaceTargetsLocked(source, observation, edges);
        }
    }

    private void ReplaceTargetsLocked(NexusModIdentity source, SourceObservation observation,
        Dictionary<NexusModIdentity, NexusModRequirementEdge> edges)
    {
        foreach (var (target, previous) in observation.Edges.ToArray())
        {
            if (!edges.TryGetValue(target, out var edge) || edge != previous.Edge)
                RemoveTargetLocked(source, target, observation);
        }
        foreach (var (target, edge) in edges)
        {
            if (observation.Edges.ContainsKey(target))
                continue;
            if (!_targets.TryGetValue(target, out var bySource))
                _targets[target] = bySource = [];
            var incoming = new Incoming(edge, new Scope(observation.Session, observation.Access));
            observation.Edges.Add(target, incoming);
            bySource.Add(source, incoming);
        }
    }

    internal void Remove(NexusModIdentity source)
    {
        lock (_gate)
        {
            if (_sources.TryGetValue(source, out var current))
                RemoveLocked(source, current);
        }
    }

    internal Incoming[] LoadIncoming(NexusModIdentity target)
    {
        lock (_gate)
            return _targets.TryGetValue(target, out var sources)
                ? sources.Values.Where(item => item.Authorization.IsCurrent).ToArray()
                : [];
    }

    internal NexusRequirementProjectedEdge? ProjectReverseRow(
        NexusRequirementProjectedEdge row, Incoming? account, NexusApiClient? displayApi)
    {
        if (account is not null && ReferenceEquals(account.Edge, row.Edge))
        {
            if (!account.Authorization.IsCurrent)
                return null;
            row = row with { ReverseAuthorization = account.Authorization };
        }

        var source = row.Edge.Source;
        if (NexusGameIdentityBridge.TryGetGameDomain(source.GameId, out var domain) &&
            displayApi?.TryGetCachedAdultDisplay(domain, source.ModId, out var display) == true && display is not null)
        {
            RememberAdultClassification(source);
            return row with { ContentAccess = NexusAdultContentAccess.AdultAllowed, ReverseAdultDisplay = display };
        }
        return IsKnownAdult(source) ? row with { ContentAccess = NexusAdultContentAccess.AdultRestricted } : row;
    }

    private bool IsKnownAdult(NexusModIdentity source)
    {
        lock (_gate)
            return _knownAdult.Contains(source);
    }

    private void RememberAdultClassification(NexusModIdentity source)
    {
        lock (_gate)
        {
            if (!_disposed)
                _knownAdult.Add(source);
        }
    }

    private void RemoveLocked(NexusModIdentity source, SourceObservation observation)
    {
        _sources.Remove(source);
        foreach (var target in observation.Edges.Keys.ToArray())
            RemoveTargetLocked(source, target, observation);
        observation.Unregister();
    }

    private void RemoveTargetLocked(NexusModIdentity source, NexusModIdentity target, SourceObservation observation)
    {
        var incoming = observation.Edges[target];
        observation.Edges.Remove(target);
        var sources = _targets[target];
        sources.Remove(source);
        if (sources.Count == 0)
            _targets.Remove(target);
        // The only consumers schedule a UI-thread projection update; no I/O or wait.
        incoming.Authorization.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var (source, item) in _sources.ToArray())
                RemoveLocked(source, item);
            _knownAdult.Clear();
        }
    }

    internal sealed class Scope : IDisposable
    {
        private readonly CancellationTokenSource _removed = new();
        private readonly CancellationToken _session;
        private readonly CancellationToken _access;
        internal CancellationToken Removed { get; }
        internal bool IsCurrent => !_session.IsCancellationRequested && !_access.IsCancellationRequested &&
            !Removed.IsCancellationRequested;

        internal Scope(CancellationToken session, CancellationToken access)
        {
            _session = session;
            _access = access;
            Removed = _removed.Token;
        }

        public void Dispose()
        {
            _removed.Cancel();
            _removed.Dispose();
        }
    }

    internal sealed record Incoming(NexusModRequirementEdge Edge, Scope Authorization);

    private sealed class SourceObservation(CancellationToken session, CancellationToken access)
    {
        internal CancellationToken Session { get; } = session;
        internal CancellationToken Access { get; } = access;
        internal Dictionary<NexusModIdentity, Incoming> Edges { get; } = [];
        internal CancellationTokenRegistration SessionWatch { get; set; }
        internal CancellationTokenRegistration AccessWatch { get; set; }

        // Do not wait for a callback that can be waiting to acquire _gate.
        internal void Unregister()
        {
            SessionWatch.Unregister();
            AccessWatch.Unregister();
        }
    }
}

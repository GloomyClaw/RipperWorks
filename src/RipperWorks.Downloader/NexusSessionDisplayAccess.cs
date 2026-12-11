using System.Runtime.ExceptionServices;
using RipperWorks.Core;

namespace RipperWorks.Downloader;

// One transport-owned memory cache. It never keeps a lease, bearer, file proof or signed URL.
// Each exact resource has its own revocable signal; preference loss invalidates all adult signals.
internal sealed class NexusSessionDisplayAccess
{
    private readonly object _gate = new();
    private CancellationToken _generation;
    private readonly Dictionary<long, Flight<NexusAdultContentClassification>> _classifications = [];
    private readonly Dictionary<long, Flight<NexusProtectedResource>> _resources = [];
    private readonly Dictionary<long, Flight<NexusModDisplaySnapshot>> _ordinary = [];
    private readonly Dictionary<long, Flight<bool>> _fileReadiness = [];
    private readonly Dictionary<int, Flight<bool?>> _preference = [];

    internal void ObserveGeneration(CancellationToken session)
    {
        lock (_gate)
        {
            session.ThrowIfCancellationRequested();
            if (_generation == session)
                return;
            ClearAll();
            _generation = session;
        }
    }

    internal void Reset()
    {
        lock (_gate)
            ClearAll();
    }

    internal void Reject(CancellationToken session, NexusApiRead route, long? resource, NexusApiReadFailure reason)
    {
        lock (_gate)
        {
            if (_generation != session)
                return;
            if (reason == NexusApiReadFailure.Unauthorized)
                ClearAll();
            else if (reason is NexusApiReadFailure.Forbidden or NexusApiReadFailure.LegalRestriction ||
                route == NexusApiRead.Mod && reason is NexusApiReadFailure.Restricted or NexusApiReadFailure.UnknownClassification)
            {
                if (route == NexusApiRead.GraphAdultPreference)
                {
                    Clear(_preference);
                    Clear(_resources);
                    Clear(_fileReadiness);
                }
                else if (resource is { } id)
                {
                    Remove(_resources, id);
                    Remove(_ordinary, id);
                    Remove(_classifications, id);
                    Remove(_fileReadiness, id);
                }
            }
        }
    }

    internal Task<NexusAdultContentClassification> ClassificationAsync(CancellationToken session, long mod,
        Func<CancellationToken, Task<NexusAdultContentClassification>> load, CancellationToken caller) =>
        ReadAsync(_classifications, mod, session, load, caller);

    internal Task<NexusModDisplaySnapshot> OrdinaryAsync(CancellationToken session, long mod,
        Func<CancellationToken, Task<NexusModDisplaySnapshot>> load, CancellationToken caller) =>
        ReadAsync(_ordinary, mod, session, load, caller);

    internal Task<bool?> PreferenceAsync(CancellationToken session, Func<CancellationToken, Task<bool?>> load, CancellationToken caller) =>
        ReadAsync(_preference, 0, session, load, caller);

    internal Task<NexusProtectedResource> ResourceAsync(CancellationToken session, long mod,
        Func<CancellationToken, Task<NexusProtectedResource>> load, CancellationToken caller) =>
        ReadAsync(_resources, mod, session, load, caller);

    internal Task<bool> FileReadinessAsync(CancellationToken session, long mod,
        Func<CancellationToken, Task<bool>> load, CancellationToken caller) =>
        ReadAsync(_fileReadiness, mod, session, load, caller);

    internal bool TryGetResource(long mod, out NexusProtectedResource? resource)
    {
        lock (_gate)
        {
            _resources.TryGetValue(mod, out var slot);
            resource = slot?.Work.IsCompletedSuccessfully == true && !slot.Token.IsCancellationRequested
                ? slot.Work.Result.Value : null;
            return resource is not null;
        }
    }

    private async Task<T> ReadAsync<TKey, T>(Dictionary<TKey, Flight<T>> slots, TKey key, CancellationToken session,
        Func<CancellationToken, Task<T>> load, CancellationToken caller) where TKey : notnull
    {
        if (!session.CanBeCanceled)
            return await load(caller).ConfigureAwait(false);
        caller.ThrowIfCancellationRequested();
        session.ThrowIfCancellationRequested();
        Flight<T> slot;
        lock (_gate)
        {
            if (_generation != session)
                throw new OperationCanceledException(session);
            if (!slots.TryGetValue(key, out slot!))
            {
                slot = new(session, load);
                slots.Add(key, slot);
            }
            slot.Waiters++;
        }
        try
        {
            var result = await slot.Work.WaitAsync(caller).ConfigureAwait(false);
            result.Error?.Throw();
            slot.Token.ThrowIfCancellationRequested();
            return result.Value!;
        }
        finally
        {
            lock (_gate)
            {
                slot.Waiters--;
                if (slot.Waiters == 0 && slots.TryGetValue(key, out var current) && ReferenceEquals(slot, current) &&
                    (!slot.Work.IsCompletedSuccessfully || slot.Work.Result.Error is not null))
                    Remove(slots, key);
            }
        }
    }

    private void ClearAll()
    {
        Clear(_preference);
        Clear(_resources);
        Clear(_ordinary);
        Clear(_classifications);
        Clear(_fileReadiness);
    }

    private static void Clear<TKey, T>(Dictionary<TKey, Flight<T>> slots) where TKey : notnull
    {
        foreach (var slot in slots.Values)
            slot.Revoke();
        slots.Clear();
    }

    private static void Remove<TKey, T>(Dictionary<TKey, Flight<T>> slots, TKey key) where TKey : notnull
    {
        if (slots.Remove(key, out var slot))
            slot.Revoke();
    }

    private sealed class Flight<T>
    {
        private readonly CancellationTokenSource _source;

        internal Flight(CancellationToken session, Func<CancellationToken, Task<T>> loader)
        {
            _source = CancellationTokenSource.CreateLinkedTokenSource(session);
            Token = _source.Token;
            Work = RunAsync(loader);
        }

        internal int Waiters { get; set; }
        internal CancellationToken Token { get; }
        internal Task<(T? Value, ExceptionDispatchInfo? Error)> Work { get; }

        // All our cancellation callbacks only post presentation work or cancel typed HTTP.
        internal void Revoke()
        {
            try { _source.Cancel(); }
            finally { _source.Dispose(); }
        }

        private async Task<(T?, ExceptionDispatchInfo?)> RunAsync(Func<CancellationToken, Task<T>> loader)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try { return (await loader(Token).ConfigureAwait(false), null); }
            catch (Exception failure) { return (default, ExceptionDispatchInfo.Capture(failure)); }
        }
    }
}

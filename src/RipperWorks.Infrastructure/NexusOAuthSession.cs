using System.Security.Cryptography;
using System.Text.Json;
using RipperWorks.Core;

namespace RipperWorks.Infrastructure;

internal enum NexusSignInState
{
    SignedOut, Authorizing, Restoring, SignedIn, Refreshing, TemporaryFailure, ReauthenticationRequired, SigningOut
}

internal enum NexusSignInIssue
{
    None, InvalidCallback, NoActiveAttempt, AttemptExpired, StateMismatch, Denied, BrowserUnavailable,
    ProtocolConflict, TemporaryFailure, RateLimited, ReauthenticationRequired, StorageFailure, CleanupFailed
}

internal sealed record NexusSignInStatus(NexusSignInState State, NexusSignInIssue Issue = NexusSignInIssue.None,
    string? DisplayName = null);

// The API boundary uses this narrow in-memory lease; presentation receives only NexusSignInStatus.
internal sealed class NexusBearerLease(string value, CancellationToken cancellation, string subject)
{
    internal string Value { get; } = value;
    internal CancellationToken Cancellation { get; } = cancellation;
    internal string Subject { get; } = subject;
}

internal sealed class NexusOAuthSession(
    INexusOAuthEndpoint endpoint, INexusOAuthTokenStore store, TimeProvider clock) : IApplicationModule
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _storage = new(1, 1);
    private readonly List<Task> _work = [];
    private Generation _generation = new();
    private Attempt? _attempt;
    private Active? _active;
    private Task? _refresh;
    private DeferredRefresh? _deferredRefresh;
    private Task? _signOut;
    private Task? _stop;
    private Task? _attemptExpiry;
    private NexusSignInStatus _status = new(NexusSignInState.SignedOut);
    private bool _started;
    private bool _stopping;
    private bool _durableCleanupFailed;
    private bool _updateReserved;

    internal bool TryReserveForApplicationUpdate()
    {
        lock (_gate)
        {
            if (!_started || _stopping || _updateReserved || _attempt is not null ||
                _work.Any(task => !ReferenceEquals(task, _attemptExpiry) && !task.IsCompleted))
                return false;
            return _updateReserved = true;
        }
    }

    internal void ReleaseApplicationUpdate()
    {
        lock (_gate)
            _updateReserved = false;
    }

    internal event Action? Changed;
    public string Name => "Nexus OAuth";
    internal NexusSignInStatus Status { get { lock (_gate) return _status; } }
    internal (CancellationToken Generation, bool CanRead) ReadContext
    {
        get { lock (_gate) return (_generation.Token, _active is not null && !_stopping); }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_started || _stopping)
                throw new InvalidOperationException("The Nexus session runtime was already used.");
            _started = true;
            _status = new(NexusSignInState.Restoring);
            var generation = _generation;
            TrackLocked(() => RestoreAsync(generation));
        }
        RaiseChanged();
        return Task.CompletedTask;
    }

    internal Uri? Begin()
    {
        Uri uri;
        lock (_gate)
        {
            if (!_started || _stopping || _updateReserved || (_status.State is not (NexusSignInState.SignedOut or
                NexusSignInState.ReauthenticationRequired or NexusSignInState.TemporaryFailure)) ||
                (_status.Issue is NexusSignInIssue.CleanupFailed or NexusSignInIssue.StorageFailure or NexusSignInIssue.RateLimited))
                return null;
            RenewLocked();
            var generation = _generation;
            var attempt = new Attempt(NexusOAuthProtocol.NewProof(), NexusOAuthProtocol.NewProof(), clock.GetTimestamp());
            _attempt = attempt;
            _status = new(NexusSignInState.Authorizing);
            uri = NexusOAuthProtocol.Authorize(attempt.State, attempt.Verifier);
            _attemptExpiry = TrackLocked(() => ExpireAsync(generation, attempt));
        }
        RaiseChanged();
        return uri;
    }

    internal Task<NexusSignInIssue> AcceptCallbackAsync(string raw)
    {
        if (!NexusOAuthProtocol.TryParseCallback(raw, out var callback))
            return Task.FromResult(NexusSignInIssue.InvalidCallback);
        Task? exchange = null;
        NexusSignInIssue result;
        lock (_gate)
        {
            if (!_started || _stopping || _updateReserved || _attempt is not { } attempt)
                return Task.FromResult(NexusSignInIssue.NoActiveAttempt);
            if (clock.GetElapsedTime(attempt.Started) >= NexusOAuthProtocol.AttemptLifetime)
            {
                _attempt = null;
                result = NexusSignInIssue.AttemptExpired;
                _status = new(NexusSignInState.SignedOut, result);
            }
            else if (!NexusOAuthProtocol.SameState(attempt.State, callback!.State))
                return Task.FromResult(NexusSignInIssue.StateMismatch);
            else
            {
                // Claim before I/O. Neither a concurrent nor a retried callback can spend the code.
                _attempt = null;
                result = callback.Code is null ? NexusSignInIssue.Denied : NexusSignInIssue.None;
                if (callback.Code is { } code)
                {
                    var generation = _generation;
                    exchange = TrackLocked(() => ExchangeAsync(generation, attempt.Verifier, code));
                }
                else
                    _status = new(NexusSignInState.SignedOut, result);
            }
        }
        RaiseChanged();
        return exchange is null ? Task.FromResult(result) : AwaitExchangeAsync(exchange);
    }

    private static async Task<NexusSignInIssue> AwaitExchangeAsync(Task task)
    {
        await task.ConfigureAwait(false);
        // Completion is transport acceptance; the status projection reports exchange outcome.
        return NexusSignInIssue.None;
    }

    internal Task CancelAuthorizationAsync(NexusSignInIssue issue = NexusSignInIssue.None) =>
        BeginSignOutAsync(authorizationOnly: true, issue);

    internal async Task<NexusBearerLease?> GetBearerAsync(CancellationToken caller)
    {
        Task? refresh;
        Generation generation;
        lock (_gate)
        {
            generation = _generation;
            if (_stopping || _updateReserved || !_started || caller.IsCancellationRequested)
                return null;
            if (_refresh is { IsCompleted: false })
                refresh = _refresh;
            else if (_deferredRefresh is { } deferred)
            {
                if (clock.GetElapsedTime(deferred.RejectedAt) < TimeSpan.FromMinutes(1))
                    return null;
                _deferredRefresh = null;
                _status = new(NexusSignInState.Refreshing);
                refresh = _refresh = TrackLocked(() => RefreshAsync(generation, deferred.Session));
            }
            else if (_active is not { } active)
                return null;
            else if (Usable(active, skew: true))
                return new NexusBearerLease(active.Tokens.Access, generation.Token, active.Account.Subject);
            else if (active.Tokens.Refresh is { } refreshValue)
            {
                _status = new(NexusSignInState.Refreshing, DisplayName: active.Account.DisplayName);
                var persisted = new NexusStoredSession(refreshValue, active.Account.Subject);
                refresh = _refresh = TrackLocked(() => RefreshAsync(generation, persisted));
            }
            else
            {
                _active = null;
                RenewLocked();
                _status = new(NexusSignInState.ReauthenticationRequired, NexusSignInIssue.ReauthenticationRequired);
                refresh = null;
            }
        }
        RaiseChanged();
        if (refresh is not null)
            await refresh.WaitAsync(caller).ConfigureAwait(false);
        lock (_gate)
        {
            return IsCurrentLocked(generation) && !caller.IsCancellationRequested && _active is { } active &&
                   Usable(active, skew: false)
                ? new NexusBearerLease(active.Tokens.Access, generation.Token, active.Account.Subject) : null;
        }
    }

    internal Task LogoutAsync() => BeginSignOutAsync(authorizationOnly: false, NexusSignInIssue.None);

    private Task BeginSignOutAsync(bool authorizationOnly, NexusSignInIssue issue)
    {
        Task work;
        lock (_gate)
        {
            if (!_started || _stopping || _updateReserved)
                return Task.CompletedTask;
            if (_signOut is { IsCompleted: false } signOut)
                return signOut;
            if (authorizationOnly && _status.State != NexusSignInState.Authorizing)
                return Task.CompletedTask;
            _attempt = null;
            _active = null;
            RenewLocked();
            _status = new(NexusSignInState.SigningOut);
            var generation = _generation;
            work = _signOut = TrackLocked(() => SignOutAsync(generation, issue));
        }
        RaiseChanged();
        return work;
    }

    private async Task RestoreAsync(Generation generation)
    {
        try
        {
            var saved = await WithStorageAsync(generation, store.Read).ConfigureAwait(false);
            if (saved is null)
                SetStatus(generation, new(NexusSignInState.SignedOut));
            else
                await RefreshAsync(generation, saved).ConfigureAwait(false);
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            Fail(generation, NexusSignInIssue.StorageFailure);
        }
    }

    private async Task ExchangeAsync(Generation generation, string verifier, string code)
    {
        var reply = await endpoint.ExchangeAsync(code, verifier, generation.Token).ConfigureAwait(false);
        await CompleteAsync(generation, reply, expectedSubject: null).ConfigureAwait(false);
    }

    private async Task RefreshAsync(Generation generation, NexusStoredSession saved)
    {
        try
        {
            // Do not leave a potentially spent refresh grant restorable across process failure.
            await WithStorageAsync(generation, () => { store.Delete(); return true; }).ConfigureAwait(false);
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            Fail(generation, NexusSignInIssue.StorageFailure);
            return;
        }
        if (!IsCurrent(generation))
            return;
        var reply = await endpoint.RefreshAsync(saved.Refresh, generation.Token).ConfigureAwait(false);
        if (reply.Error == NexusOAuthFailure.RateLimited)
        {
            await DeferRefreshAsync(generation, saved).ConfigureAwait(false);
            return;
        }
        await CompleteAsync(generation, reply, saved.Subject).ConfigureAwait(false);
    }

    private async Task DeferRefreshAsync(Generation generation, NexusStoredSession saved)
    {
        // A definite rate-limit rejection did not return a rotation. Retain the grant, but never
        // repeat the request immediately. Indeterminate outcomes do not enter this branch.
        try
        {
            await WithStorageAsync(generation, () => { store.Save(saved); return true; }).ConfigureAwait(false);
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            Fail(generation, NexusSignInIssue.StorageFailure);
            return;
        }
        lock (_gate)
        {
            if (!IsCurrentLocked(generation)) return;
            _active = null;
            RenewLocked();
            _deferredRefresh = new DeferredRefresh(saved, clock.GetTimestamp());
            _status = new(NexusSignInState.TemporaryFailure, NexusSignInIssue.RateLimited);
        }
        RaiseChanged();
    }

    private async Task CompleteAsync(Generation generation, (NexusOAuthTokenSet? Tokens, NexusOAuthFailure Error) reply,
        string? expectedSubject)
    {
        if (!IsCurrent(generation))
            return;
        if (reply.Tokens is not { } tokens)
        {
            Fail(generation, Map(reply.Error));
            return;
        }
        var installedAt = clock.GetTimestamp();
        var profile = await endpoint.UserInfoAsync(tokens.Access, generation.Token).ConfigureAwait(false);
        if (profile.Account is not { } account ||
            (expectedSubject is not null && !string.Equals(expectedSubject, account.Subject, StringComparison.Ordinal)))
        {
            Fail(generation, profile.Account is null ? Map(profile.Error) : NexusSignInIssue.ReauthenticationRequired);
            return;
        }
        try
        {
            if (tokens.Refresh is { } replacement)
                await WithStorageAsync(generation, () =>
                {
                    store.Save(new NexusStoredSession(replacement, account.Subject));
                    return true;
                }).ConfigureAwait(false);
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            Fail(generation, NexusSignInIssue.StorageFailure);
            return;
        }
        lock (_gate)
        {
            if (!IsCurrentLocked(generation))
                return;
            _active = new Active(tokens, account, installedAt);
            _status = new(NexusSignInState.SignedIn, DisplayName: account.DisplayName);
        }
        RaiseChanged();
    }

    private async Task SignOutAsync(Generation generation, NexusSignInIssue issue)
    {
        try
        {
            // A requested durable sign-out outlives cancellation of the network generation.
            await _storage.WaitAsync().ConfigureAwait(false);
            try { store.Delete(); }
            finally { _storage.Release(); }
            CompleteSignOut(generation, issue, cleanupFailed: false);
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            CompleteSignOut(generation, NexusSignInIssue.CleanupFailed, cleanupFailed: true);
        }
    }

    private void CompleteSignOut(Generation generation, NexusSignInIssue issue, bool cleanupFailed)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(generation, _generation))
                return;
            _durableCleanupFailed = cleanupFailed;
            _status = new(cleanupFailed ? NexusSignInState.ReauthenticationRequired : NexusSignInState.SignedOut, issue);
        }
        RaiseChanged();
    }

    private async Task<T?> WithStorageAsync<T>(Generation generation, Func<T> action)
    {
        await _storage.WaitAsync(generation.Token).ConfigureAwait(false);
        try { return IsCurrent(generation) ? action() : default; }
        finally { _storage.Release(); }
    }

    private async Task ExpireAsync(Generation generation, Attempt attempt)
    {
        await Task.Delay(NexusOAuthProtocol.AttemptLifetime, clock, generation.Token).ConfigureAwait(false);
        lock (_gate)
        {
            if (!IsCurrentLocked(generation) || !ReferenceEquals(_attempt, attempt))
                return;
            _attempt = null;
            _status = new(NexusSignInState.SignedOut, NexusSignInIssue.AttemptExpired);
        }
        RaiseChanged();
    }

    private void SetStatus(Generation generation, NexusSignInStatus status)
    {
        lock (_gate)
        {
            if (!IsCurrentLocked(generation))
                return;
            _status = status;
        }
        RaiseChanged();
    }

    private void Fail(Generation generation, NexusSignInIssue issue)
    {
        lock (_gate)
        {
            if (!IsCurrentLocked(generation))
                return;
            _active = null;
            RenewLocked();
            _status = new(issue == NexusSignInIssue.TemporaryFailure
                ? NexusSignInState.TemporaryFailure : NexusSignInState.ReauthenticationRequired, issue);
        }
        RaiseChanged();
    }

    private bool Usable(Active active, bool skew)
    {
        var seconds = active.Tokens.ExpiresIn;
        var safety = skew ? Math.Min(60, seconds / 10) : 0;
        return clock.GetElapsedTime(active.InstalledAt) < TimeSpan.FromSeconds(seconds - safety);
    }

    private static NexusSignInIssue Map(NexusOAuthFailure failure) =>
        failure is NexusOAuthFailure.Unavailable or NexusOAuthFailure.RateLimited
            ? NexusSignInIssue.TemporaryFailure : NexusSignInIssue.ReauthenticationRequired;

    private static bool IsStorageFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or
            CryptographicException or JsonException or InvalidOperationException;

    private bool IsCurrent(Generation generation) { lock (_gate) return IsCurrentLocked(generation); }
    private bool IsCurrentLocked(Generation generation) =>
        !_stopping && ReferenceEquals(generation, _generation) && !generation.Token.IsCancellationRequested;

    private void RenewLocked()
    {
        var expired = _generation;
        _generation = new Generation();
        _refresh = null;
        _deferredRefresh = null;
        CancelLocked(expired);
    }

    private void CancelLocked(Generation generation)
    {
        var cancellation = generation.Source.CancelAsync();
        TrackLocked(async () =>
        {
            try { await cancellation.ConfigureAwait(false); }
            finally { generation.Source.Dispose(); }
        });
    }

    private Task TrackLocked(Func<Task> action)
    {
        _work.RemoveAll(work => work.IsCompletedSuccessfully);
        var task = Task.Run(async () =>
        {
            try { await action().ConfigureAwait(false); }
            catch (OperationCanceledException) { /* An owned generation ended. */ }
        });
        _work.Add(task);
        return task;
    }

    private void RaiseChanged()
    {
        var observers = Changed;
        if (observers is null)
            return;
        foreach (Action observer in observers.GetInvocationList())
        {
            try { observer(); }
            catch (Exception) { /* A UI observer does not own the session. */ }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_stop is null)
            {
                _stopping = true;
                _attempt = null;
                _active = null;
                _deferredRefresh = null;
                if (!_durableCleanupFailed && _status.State != NexusSignInState.SigningOut)
                    _status = new(NexusSignInState.SignedOut);
                CancelLocked(_generation);
                _stop = DrainAsync(_work.ToArray());
            }
            return _stop;
        }
    }

    private async Task DrainAsync(Task[] owned)
    {
        try
        {
            await Task.WhenAll(owned).ConfigureAwait(false);
            lock (_gate)
            {
                if (_durableCleanupFailed)
                    throw new IOException("The protected Nexus session was not removed.");
            }
        }
        catch (Exception) { throw new InvalidOperationException("The Nexus session could not stop cleanly."); }
        finally
        {
            endpoint.Dispose();
            _storage.Dispose();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private sealed class Generation
    {
        internal Generation() => Token = Source.Token;
        internal CancellationTokenSource Source { get; } = new();
        internal CancellationToken Token { get; }
    }

    private sealed class Attempt(string state, string verifier, long started)
    {
        internal string State { get; } = state;
        internal string Verifier { get; } = verifier;
        internal long Started { get; } = started;
    }

    private sealed class Active(NexusOAuthTokenSet tokens, NexusOAuthAccount account, long installedAt)
    {
        internal NexusOAuthTokenSet Tokens { get; } = tokens;
        internal NexusOAuthAccount Account { get; } = account;
        internal long InstalledAt { get; } = installedAt;
    }

    private sealed class DeferredRefresh(NexusStoredSession session, long rejectedAt)
    {
        internal NexusStoredSession Session { get; } = session;
        internal long RejectedAt { get; } = rejectedAt;
    }
}

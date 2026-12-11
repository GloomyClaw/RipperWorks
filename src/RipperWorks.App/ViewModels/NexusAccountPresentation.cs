using System.Diagnostics;
using System.Windows.Threading;
using RipperWorks.App.Services;
using RipperWorks.Infrastructure;

namespace RipperWorks.App.ViewModels;

internal sealed class NexusAccountPresentation : ObservableObject, IDisposable
{
    private readonly NexusOAuthSession _session;
    private readonly LocalizationService _localization;
    private readonly Dispatcher? _dispatcher;
    private readonly Func<bool> _ensureAssociation;
    private readonly Action<Uri> _openBrowser;
    private bool _disposed;
    private bool _associationFailed;
    private (CancellationToken Generation, bool CanRead) _readContext;

    internal NexusAccountPresentation(NexusOAuthSession session, LocalizationService localization,
        Func<bool>? ensureAssociation = null, Action<Uri>? openBrowser = null)
    {
        _session = session;
        _localization = localization;
        _dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
        _ensureAssociation = ensureAssociation ?? NexusOAuthRegistration.Ensure;
        _openBrowser = openBrowser ?? OpenSystemBrowser;
        _readContext = _session.ReadContext;
        SignInCommand = new AsyncRelayCommand(SignInAsync, CanSignIn);
        CancelCommand = new AsyncRelayCommand(() => _session.CancelAuthorizationAsync(),
            () => !_disposed && _session.Status.State == NexusSignInState.Authorizing);
        SignOutCommand = new AsyncRelayCommand(_session.LogoutAsync,
            () => !_disposed && (_session.Status.State is NexusSignInState.SignedIn or NexusSignInState.Refreshing or
                NexusSignInState.Restoring || _session.Status.Issue is NexusSignInIssue.StorageFailure or
                NexusSignInIssue.CleanupFailed or NexusSignInIssue.RateLimited));
        _session.Changed += Refresh;
        _localization.LanguageChanged += OnLanguageChanged;
    }

    public AsyncRelayCommand SignInCommand { get; }
    public string SeparateSessionsHint => _localization.Get("NexusSeparateSessionsHint");
    internal CancellationToken ReadGeneration => _session.ReadContext.Generation;
    internal bool CanReadNexus => _session.ReadContext.CanRead;
    internal event Action<CancellationToken>? AuthorizationChanged;
    public AsyncRelayCommand CancelCommand { get; }
    public AsyncRelayCommand SignOutCommand { get; }
    public string SignInLabel => _localization.Get("NexusOAuthSignIn");
    public string CancelLabel => _localization.Get("NexusOAuthCancel");
    public string SignOutLabel => _localization.Get(
        _session.Status.Issue is NexusSignInIssue.CleanupFailed or NexusSignInIssue.StorageFailure
            ? "NexusOAuthRetryCleanup" : "NexusOAuthSignOut");
    public string AccountName => _session.Status.DisplayName ?? "";
    public string StatusText
    {
        get
        {
            var state = _session.Status;
            return _localization.Get(_associationFailed ? "NexusOAuthProtocolConflict"
                : state.Issue != NexusSignInIssue.None ? "NexusOAuth" + state.Issue
                : "NexusOAuth" + state.State);
        }
    }

    private bool CanSignIn()
    {
        var status = _session.Status;
        return !_disposed && status.State is (NexusSignInState.SignedOut or NexusSignInState.TemporaryFailure or
            NexusSignInState.ReauthenticationRequired) &&
            status.Issue is not (NexusSignInIssue.StorageFailure or NexusSignInIssue.CleanupFailed or NexusSignInIssue.RateLimited);
    }

    private async Task SignInAsync()
    {
        try { _associationFailed = !await Task.Run(_ensureAssociation); }
        catch (Exception) { _associationFailed = true; }
        if (_disposed)
            return;
        Refresh();
        if (_associationFailed || _session.Begin() is not { } uri)
            return;
        try { _openBrowser(uri); }
        catch (Exception)
        {
            await _session.CancelAuthorizationAsync(NexusSignInIssue.BrowserUnavailable);
        }
    }

    private static void OpenSystemBrowser(Uri uri)
    {
        using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (_dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(Refresh);
            return;
        }
        if (_disposed)
            return;
        var current = _session.ReadContext;
        if (current != _readContext)
        {
            _readContext = current;
            AuthorizationChanged?.Invoke(current.Generation);
        }
        foreach (var property in new[] { nameof(StatusText), nameof(AccountName), nameof(SignInLabel),
                     nameof(CancelLabel), nameof(SignOutLabel), nameof(SeparateSessionsHint) })
            OnPropertyChanged(property);
        SignInCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        SignOutCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _disposed = true;
        _session.Changed -= Refresh;
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using RipperWorks.App.Services;
using RipperWorks.App.Services.AppUpdates;

namespace RipperWorks.App.ViewModels;

public sealed partial class AppUpdateViewModel : ObservableObject
{
    private const string OfficialProject = "https://github.com/GloomyClaw/RipperWorks";
    private readonly LocalizationService _localization;
    private string? _statusKey;
#if RW_UPDATES_ONLINE
    private readonly AppUpdateCoordinator _coordinator;
    private readonly CancellationTokenSource _stop = new();
    private GitHubRelease? _release;
    private Task? _scheduled;
    private Task? _manual;
    private Task? _saving;
    private bool _stopping;
#endif

    internal AppUpdateViewModel(LocalizationService localization, string dataRoot)
    {
        _localization = localization;
        _localization.LanguageChanged += LanguageChanged;
        OpenReleaseCommand = new RelayCommand(OpenOfficial);
#if RW_UPDATES_ONLINE
#if RW_UPDATES_TEST_FIXTURE
        var client = new System.Net.Http.HttpClient(new SyntheticUpdateFeed(dataRoot));
#else
        var client = GitHubReleaseClient.NewClient();
#endif
        var clock = TimeProvider.System;
        _coordinator = new AppUpdateCoordinator(new GitHubReleaseClient(client, clock, TimeSpan.FromSeconds(15)),
            new AppUpdatePreferencesStore(Path.Combine(dataRoot, "AppUpdates")), clock,
            AppReleaseVersion.Parse(AppReleaseVersion.InstalledText), client);
        CheckCommand = new AsyncRelayCommand(() => _manual = CheckAsync(), () => !_stopping);
        ToggleAutoCheckCommand = new AsyncRelayCommand(() => _saving = ChangePreferenceAsync(
            () => _coordinator.SetAutoCheckAsync(!_coordinator.Preferences.AutoCheck, _stop.Token)), CanSavePreference);
        RemindCommand = new AsyncRelayCommand(() => _saving = ChangePreferenceAsync(() =>
            _release is { } release ? _coordinator.RemindLaterAsync(release, _stop.Token) : Task.CompletedTask),
            () => CanSavePreference() && _release is not null);
#endif
#if RW_UPDATES_FULL
        InitializeFull(dataRoot, client);
#endif
    }

    public ICommand OpenReleaseCommand { get; }
    public ICommand? CheckCommand { get; }
    public ICommand? ToggleAutoCheckCommand { get; }
    public ICommand? RemindCommand { get; }
    public string Heading => _localization.Get("AppUpdatesHeading");
    public string Installed => _localization.Format("AppUpdatesInstalled", AppReleaseVersion.InstalledText);
    public string CheckLabel => _localization.Get("AppUpdatesCheck");
    public string AutoCheckLabel => _localization.Get("AppUpdatesAutoCheck");
    public string RemindLabel => _localization.Get("AppUpdatesRemind");
    public string Status => _statusKey is null ? "" : _localization.Get(_statusKey);
    public string OpenLabel => _localization.Get(HasRelease ? "AppUpdatesOpenRelease" : "AppUpdatesOpenProject");
#if RW_UPDATES_ONLINE
    private bool CanSavePreference() => !_stopping && _saving is not { IsCompleted: false };

    public bool Online => true;
    public bool AutoCheck => _coordinator.Preferences.AutoCheck;
    public bool HasRelease => _release is not null;
    public bool HasNotification => _release is { } release && _coordinator.CanNotify(release);
    public string Available => _release is { } release ? _localization.Format("AppUpdatesAvailable", release.Version) : "";
    public string Notes => _release?.Notes ?? "";
    public string PackageSize => _release?.Package is { } package ? _localization.Format("AppUpdatesSize", package.Size) : "";
    public string LastCheck => _localization.Format("AppUpdatesLastCheck",
        _coordinator.Preferences.LastSuccessUtc?.ToLocalTime().ToString("g", _localization.Culture) ?? "—");
#else
    public bool Online => false;
    public bool AutoCheck => false;
    public bool HasRelease => false;
    public bool HasNotification => false;
    public string Available => "";
    public string Notes => "";
    public string PackageSize => "";
    public string LastCheck => "";
#endif
#if !RW_UPDATES_FULL
    public bool Full => false;
    public ICommand? PrepareCommand => null;
    public ICommand? CancelCommand => null;
    public string PrepareLabel => "";
    public string CancelLabel => "";
    public int Progress => 0;
    public bool IsPreparing => false;
    public bool CanShowApply => false;
    public string ApplyLabel => "";
    public string PreparedVersion => "";
    public ICommand? ApplyCommand => null;
#endif

    internal async Task LoadAsync(CancellationToken token)
    {
#if RW_UPDATES_ONLINE
        await _coordinator.InitializeAsync(token);
#if RW_UPDATES_FULL
        await LoadFullAsync(token);
#endif
#else
        await Task.CompletedTask;
#endif
    }

    internal void ScheduleStartupCheck()
    {
#if RW_UPDATES_ONLINE
        if (!_stopping && _scheduled is null && _coordinator.AutoCheckDue)
            _scheduled = ScheduledCheckAsync();
#endif
    }

#if RW_UPDATES_ONLINE
    private async Task ScheduledCheckAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), _stop.Token);
            if (_coordinator.AutoCheckDue)
                await CheckAsync();
        }
        catch (OperationCanceledException) when (_stopping) { }
    }

    private async Task CheckAsync()
    {
        SetStatus("AppUpdatesChecking");
        try
        {
            var result = await _coordinator.CheckAsync();
            if (_stopping)
                return;
            _release = result.Release;
            SetStatus(result.Issue == ReleaseCheckIssue.None
                ? (!HasRelease ? "AppUpdatesCurrent" : null) : $"AppUpdates{result.Issue}");
            Refresh();
        }
        catch (OperationCanceledException) when (_stopping) { }
    }

    private async Task ChangePreferenceAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_stopping) { }
        catch (Exception ex) when (AppUpdatePreferencesStore.IsFileError(ex)) { SetStatus("AppUpdatesStorageError"); }
        finally { Refresh(); }
    }
#endif

    internal async Task StopAsync()
    {
        _localization.LanguageChanged -= LanguageChanged;
#if RW_UPDATES_ONLINE
        if (_stopping)
            return;
        _stopping = true;
        _stop.Cancel();
        _coordinator.CancelPendingCheck();
#if RW_UPDATES_FULL
        await StopFullAsync();
#endif
        await Task.WhenAll(_manual ?? Task.CompletedTask, _scheduled ?? Task.CompletedTask, _saving ?? Task.CompletedTask);
        await _coordinator.DisposeAsync();
        _stop.Dispose();
#else
        await Task.CompletedTask;
#endif
    }

    private void OpenOfficial()
    {
#if RW_UPDATES_ONLINE
        var path = _release?.Page.AbsoluteUri ?? OfficialProject;
#else
        const string path = OfficialProject;
#endif
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetStatus("AppUpdatesOpenFailed");
        }
    }

    private void SetStatus(string? key) => SetProperty(ref _statusKey, key, nameof(Status));

    private void LanguageChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        OnPropertyChanged(string.Empty);
        (RemindCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (ToggleAutoCheckCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
#if RW_UPDATES_FULL
        RefreshFull();
#endif
    }
}

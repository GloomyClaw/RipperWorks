#if RW_UPDATES_FULL
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Input;
using RipperWorks.App.Services;
using RipperWorks.App.Services.AppUpdates;

namespace RipperWorks.App.ViewModels;

public sealed partial class AppUpdateViewModel
{
    private bool _canVerify;
    private CancellationTokenSource? _transfer;
    private Task? _transferTask;
    private Task? _applyTask;
    private Func<StagedAppUpdate, GitHubRelease, string, CancellationToken, Task<string>>? _apply;
    private string? _dataRoot;
    private bool _canApplyLayout;
    private bool _applying;
    private StagedAppUpdate? _prepared;
    private int _progress;

    public bool Full => true;
    public ICommand? PrepareCommand { get; private set; }
    public ICommand? CancelCommand { get; private set; }
    public string PrepareLabel => _localization.Get("AppUpdatesPrepare");
    public string CancelLabel => _localization.Get("Cancel");
    public int Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    public bool IsPreparing => _transfer is not null;
    public bool CanShowApply => _apply is not null && _canApplyLayout && _prepared is not null;
    public ICommand? ApplyCommand { get; private set; }
    public string ApplyLabel => _localization.Get("AppUpdatesApply");
    public string PreparedVersion => _prepared is null ? "" :
        _localization.Format("AppUpdatesPreparedVersion", _prepared.Manifest.Version);

    private void InitializeFull(string dataRoot, HttpClient client)
    {
        _dataRoot = dataRoot;
        var key = SignedUpdateManifest.ReadPinnedKey(typeof(AppUpdateViewModel).Assembly);
        var staging = Path.Combine(dataRoot, "AppUpdates", "Staging");
        if (key is not null && Environment.ProcessPath is { } exe &&
            !UpdateLocalPath.Overlaps(Path.GetDirectoryName(exe)!, staging) &&
            !UpdateLocalPath.Overlaps(AppContext.BaseDirectory, staging))
        {
            _canVerify = true;
            _coordinator.UseStager(new AppUpdateStager(staging,
                new GitHubUpdateAssetFetcher(client), TimeProvider.System, key));
        }
        PrepareCommand = new AsyncRelayCommand(() => _transferTask = PrepareAsync(), CanPrepare);
        CancelCommand = new RelayCommand(() => _transfer?.Cancel(), () => IsPreparing);
        ApplyCommand = new AsyncRelayCommand(() => _applyTask = ApplyAsync(), () => CanShowApply && !_stopping && !_applying && !IsPreparing);
    }

    internal void AttachApply(Func<StagedAppUpdate, GitHubRelease, string, CancellationToken, Task<string>> apply)
    {
        _apply = apply;
        RefreshFull();
    }

    private async Task LoadFullAsync(CancellationToken token)
    {
        try
        {
            var state = await Task.Run(() =>
            {
                if (Environment.ProcessPath is not { } exe || !_canVerify || !UpdateDisk.IsPortableHost(exe))
                    return (false, (ApplyPhase?)null);
                var active = ApplyJournal.Active(Path.GetDirectoryName(exe)!);
                return (true, active?.ReadState().Phase);
            }, token);
            _canApplyLayout = state.Item1;
            if (state.Item2 is ApplyPhase.Committed)
                SetStatus("AppUpdatesApplied");
            else if (state.Item2 is ApplyPhase.RolledBack or ApplyPhase.Refused)
                SetStatus(state.Item2 == ApplyPhase.RolledBack ? "AppUpdatesRestored" : "AppUpdatesApplyRefused");
            if (_canApplyLayout)
                _prepared = await _coordinator.FindPreparedAsync(token);
            RefreshFull();
        }
        catch (Exception ex) when (AppUpdatePreferencesStore.IsFileError(ex) || ex is JsonException)
        {
            SetStatus("AppUpdatesStorageError");
        }
    }

    private async Task ApplyAsync()
    {
        if (_apply is not { } apply || _prepared is not { } staged || _dataRoot is not { } root ||
            !CanShowApply || _stopping || _applying || !new UserDialogService(_localization).Confirm(
                _localization.Format("AppUpdatesApplyQuestion", staged.Manifest.Version), Heading,
                _localization.Get("Cancel"), ApplyLabel))
            return;
        _applying = true;
        SetStatus("AppUpdatesCheckingInstallation");
        RefreshFull();
        try
        {
            var release = await _coordinator.RequireCurrentAsync(staged.Manifest.Version, staged.Manifest.ReleaseId, _stop.Token);
            SetStatus(await apply(staged, release, root, _stop.Token));
        }
        catch (FreshReleaseException failure) { SetStatus(failure.StatusKey); }
        catch (OperationCanceledException) when (_stopping) { SetStatus("AppUpdatesCanceled"); }
        finally
        {
            _applying = false;
            RefreshFull();
        }
    }

    private bool CanPrepare() => !_stopping && !_applying && !IsPreparing && _canVerify &&
        _release is { Immutable: true, Package: not null, Manifest: not null, Signature: not null } release &&
        _prepared?.Manifest.Version != release.Version;

    private async Task PrepareAsync()
    {
        if (!CanPrepare() || _release is not { } target || !new UserDialogService(_localization).Confirm(
            _localization.Format("AppUpdatesPrepareQuestion", target.Version), Heading,
            _localization.Get("Cancel"), PrepareLabel))
            return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _transfer = cancellation;
        Progress = 0;
        RefreshFull();
        SetStatus("AppUpdatesPreparing");
        try
        {
            _prepared = await _coordinator.PrepareAsync(target, new Progress<int>(value => Progress = value), cancellation.Token);
            SetStatus("AppUpdatesPrepared");
        }
        catch (OperationCanceledException)
        {
            SetStatus(cancellation.IsCancellationRequested ? "AppUpdatesCanceled" : "AppUpdatesTimedOut");
        }
        catch (UpdateSpaceException) { SetStatus("AppUpdatesNoSpace"); }
        catch (UpdateTransactionLimitException) { SetStatus("AppUpdatesTransactionLimit"); }
        catch (FreshReleaseException failure) { SetStatus(failure.StatusKey); }
        catch (HttpRequestException) { SetStatus("AppUpdatesOffline"); }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException or InvalidOperationException)
        {
            SetStatus("AppUpdatesUntrusted");
        }
        catch (Exception ex) when (AppUpdatePreferencesStore.IsFileError(ex)) { SetStatus("AppUpdatesStorageError"); }
        finally
        {
            _transfer = null;
            RefreshFull();
        }
    }

    private void RefreshFull()
    {
        OnPropertyChanged(nameof(IsPreparing));
        OnPropertyChanged(nameof(CanShowApply));
        OnPropertyChanged(nameof(PreparedVersion));
        (PrepareCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (CancelCommand as RelayCommand)?.NotifyCanExecuteChanged();
        (ApplyCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
    }

    private Task StopFullAsync() => Task.WhenAll(_transferTask ?? Task.CompletedTask, _applyTask ?? Task.CompletedTask);
}
#endif

using System.ComponentModel;
using System.Windows;
using Microsoft.Win32;
using RipperWorks.App.Services;
using RipperWorks.Core;
using RipperWorks.Infrastructure;

namespace RipperWorks.App.ViewModels;

public sealed class LanguagePackageSettingsViewModel : ObservableObject, IDisposable
{
    private readonly SettingsViewModel _settings;
    private readonly LocalizationService _localization;
    private readonly LanguagePackageStore _store;
    private readonly SettingsSession _session;
    private readonly IUserDialogService _dialogs;
    private readonly Func<string?> _pickFile;
    private readonly UpdateWorkGate? _updateAdmission;
    private CancellationTokenSource? _operation;
    private Task? _active;
    private bool _stopping;
    private string _status = string.Empty;

    internal LanguagePackageSettingsViewModel(SettingsViewModel settings, LanguagePackageStore store,
        SettingsSession session, IUserDialogService dialogs, Func<string?>? pickFile, UpdateWorkGate? updateAdmission)
    {
        _settings = settings;
        _localization = settings.Localization;
        _store = store;
        _session = session;
        _dialogs = dialogs;
        _pickFile = pickFile ?? PickLocalJson;
        _updateAdmission = updateAdmission;
        InstallCommand = new AsyncRelayCommand(ChooseInstallAsync, CanMutate);
        RemoveCommand = new AsyncRelayCommand(ConfirmRemoveAsync, () => CanMutate() && SelectedPackage is not null);
        _settings.PropertyChanged += SettingsChanged;
        _settings.SaveCommand.CanExecuteChanged += SaveAvailabilityChanged;
        _localization.LanguageChanged += LanguageChanged;
    }

    public AsyncRelayCommand InstallCommand { get; }
    public AsyncRelayCommand RemoveCommand { get; }
    public string InstallLabel => _localization.Get("LanguagePackageInstall");
    public string RemoveLabel => _localization.Get("LanguagePackageRemove");
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    internal bool IsBusy => _operation is not null;

    private LanguagePackage? SelectedPackage =>
        _localization.Packages.FirstOrDefault(package => package.LanguageId == _settings.SelectedLanguage);

    internal bool CanMutate() => !_stopping && !IsBusy && _settings.SaveCommand.CanExecute(null);

#if RW_LANGUAGES_ONLINE
    public OfficialLanguageSettingsViewModel? Official { get; private set; }
    internal void AttachOfficial(RipperWorks.App.Services.OfficialLanguages.OfficialLanguageCatalogService service)
    {
        Official = new(this, _localization, _dialogs, service);
        OnPropertyChanged(nameof(Official));
    }
#endif

    private string? PickLocalJson()
    {
        var dialog = new OpenFileDialog
        {
            Title = InstallLabel,
            Filter = "JSON (*.json)|*.json",
            Multiselect = false,
            CheckFileExists = true,
            CheckPathExists = true
        };
        var result = Application.Current?.MainWindow is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return result == true ? dialog.FileName : null;
    }

    private Task ChooseInstallAsync()
    {
        var file = _pickFile();
        return file is null ? Task.CompletedTask : StartOperationAsync(async token =>
        {
            var before = _localization.Packages;
            var package = await Task.Run(() => _store.InstallAsync(file, before, token), token);
            if (_stopping)
                return;
            Publish(package);
            Status = _localization.Format("LanguagePackageInstalled", package.DisplayName, package.PackageVersion) +
                (package.IgnoredStrings == 0 ? "" : _localization.Format("LanguagePackageIgnoredStrings", package.IgnoredStrings));
        });
    }

    private Task ConfirmRemoveAsync()
    {
        if (SelectedPackage is not { } package || !_dialogs.Confirm(
                _localization.Format("LanguagePackageRemoveConfirm", package.DisplayName), RemoveLabel))
            return Task.CompletedTask;
        return StartOperationAsync(async token =>
        {
            await Task.Run(() => _store.Remove(package.LanguageId), token);
            if (_stopping)
                return;
            _localization.ReplacePackages(_localization.Packages.Where(item => item.LanguageId != package.LanguageId));
            var saved = _session.Current;
            if (saved.Language == package.LanguageId)
            {
                try { await _session.SaveAsync(saved with { Language = SupportedLanguages.English }, token); }
                catch (Exception ex) when (LanguagePackageStore.IsFileRejection(ex))
                {
                    Status = _localization.Get("LanguagePackageSettingsError");
                    return;
                }
            }
            Status = _localization.Get("LanguagePackageRemoved");
        });
    }

    internal void Publish(LanguagePackage package)
    {
        if (!_stopping)
            _localization.ReplacePackages(_localization.Packages.Where(item => item.LanguageId != package.LanguageId).Append(package));
    }

    internal async Task StartOperationAsync(Func<CancellationToken, Task> action)
    {
        if (!CanMutate())
            return;
        using var admission = _updateAdmission?.TryAcquire();
        if (_updateAdmission is not null && admission is null)
        {
            Status = _localization.Get("LanguagePackageUpdateBusy");
            return;
        }
        using var operation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _operation = operation;
        _active = completion.Task;
        _settings.SaveCommand.NotifyCanExecuteChanged();
        RefreshAvailability();
        try
        {
            Status = string.Empty;
            await action(operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex) when (LanguagePackageStore.IsFileRejection(ex))
        {
            var category = ex is LanguagePackageException rejection ? rejection.Issue : LanguagePackageIssue.StorageError;
            Status = _localization.Get($"LanguagePackage{category}");
        }
        finally
        {
            admission?.Dispose();
            _active = null;
            _operation = null;
            _settings.SaveCommand.NotifyCanExecuteChanged();
            RefreshAvailability();
            completion.TrySetResult();
        }
    }

    internal void CancelOperation() => _operation?.Cancel();

    internal Task StopAsync()
    {
        _stopping = true;
        _operation?.Cancel();
        return _active ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        _stopping = true;
        _operation?.Cancel();
        _settings.PropertyChanged -= SettingsChanged;
        _settings.SaveCommand.CanExecuteChanged -= SaveAvailabilityChanged;
        _localization.LanguageChanged -= LanguageChanged;
#if RW_LANGUAGES_ONLINE
        Official?.Dispose();
#endif
    }

    private void SettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SettingsViewModel.SelectedLanguage))
            RefreshAvailability();
    }

    private void SaveAvailabilityChanged(object? sender, EventArgs args) => RefreshAvailability();
    private void RefreshAvailability()
    {
        InstallCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
#if RW_LANGUAGES_ONLINE
        Official?.RefreshAvailability();
#endif
    }

    private void LanguageChanged(object? sender, EventArgs args)
    {
        OnPropertyChanged(nameof(InstallLabel));
        OnPropertyChanged(nameof(RemoveLabel));
        Status = string.Empty;
    }
}

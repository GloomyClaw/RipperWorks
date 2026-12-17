using System.Globalization;
using RipperWorks.App.Services;
using RipperWorks.App.Services.OfficialLanguages;
using RipperWorks.Core;

namespace RipperWorks.App.ViewModels;

public sealed class OfficialLanguageSettingsViewModel : ObservableObject, IDisposable
{
    private readonly LanguagePackageSettingsViewModel _owner;
    private readonly LocalizationService _localization;
    private readonly IUserDialogService _dialogs;
    private readonly OfficialLanguageCatalogService _service;
    private SignedLanguageCatalog? _catalog;
    private string _status = "NotLoaded";
    private bool _working;
    private int _progress;
    private OfficialLanguageChoice? _selection;
    private IReadOnlyList<OfficialLanguageChoice> _rows = [];

    internal OfficialLanguageSettingsViewModel(LanguagePackageSettingsViewModel owner, LocalizationService localization,
        IUserDialogService dialogs, OfficialLanguageCatalogService service)
    {
        (_owner, _localization, _dialogs, _service) = (owner, localization, dialogs, service);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, _owner.CanMutate);
        InstallCommand = new AsyncRelayCommand(ConfirmInstallationAsync, CanInstall);
        CancelCommand = new RelayCommand(_owner.CancelOperation, () => Working);
        localization.LanguageChanged += OnLanguageChanged;
        localization.PackagesChanged += OnPackagesChanged;
    }

    public string Heading => Localize("Heading");
    public string CurrentLanguage => _localization.Format("OfficialLanguagesCurrentLanguage",
        _localization.Packages.FirstOrDefault(item => item.LanguageId == _localization.CurrentLanguage)?.DisplayName ??
        _localization.Get(_localization.CurrentLanguage == SupportedLanguages.Russian ? "Russian" : "English"));
    public string RefreshLabel => Localize("Refresh");
    public string InstallLabel => Localize(Selection?.Installed is null ? "Install" : "Update");
    public string CancelLabel => Localize("Cancel");
    public string Status => Localize(_status);
    public IReadOnlyList<OfficialLanguageChoice> Rows { get => _rows; private set => SetProperty(ref _rows, value); }
    public OfficialLanguageChoice? Selection
    {
        get => _selection;
        set
        {
            if (!SetProperty(ref _selection, value)) return;
            OnPropertyChanged(nameof(InstallLabel));
            InstallCommand.NotifyCanExecuteChanged();
        }
    }
    public bool Working { get => _working; private set => SetProperty(ref _working, value); }
    public int Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand InstallCommand { get; }
    public RelayCommand CancelCommand { get; }

    internal void RefreshAvailability()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private bool CanInstall() => _owner.CanMutate() && Selection is { CanInstall: true } choice && Rows.Contains(choice);

    private Task RefreshAsync() => RunAsync(async token =>
    {
        _catalog = null;
        RebuildRows();
        _catalog = await Task.Run(() => _service.RefreshAsync(token), token);
        RebuildRows();
        SetStatus(_catalog.Entries.Count == 0 ? "Empty" : "Verified");
    });

    private Task ConfirmInstallationAsync()
    {
        if (!CanInstall() || Selection is not { } choice) return Task.CompletedTask;
        var replaceLocal = choice.Installed is { OfficialDigest: null };
        if (!_dialogs.Confirm(_localization.Format(replaceLocal ? "OfficialLanguagesReplaceLocalConfirm" : "OfficialLanguagesInstallConfirm",
                choice.Entry.DisplayName, choice.Entry.Version, choice.Entry.Size), InstallLabel, CancelLabel, InstallLabel))
            return Task.CompletedTask;
        var installed = _localization.Packages;
        return RunAsync(async token =>
        {
            IProgress<int> progress = new Progress<int>(value => { if (Working) Progress = value; });
            var package = await Task.Run(() => _service.InstallAsync(choice.Entry, installed, choice.Installed, progress, token), token);
            _owner.Publish(package);
            SetStatus("Installed");
        });
    }

    private Task RunAsync(Func<CancellationToken, Task> action) => _owner.StartOperationAsync(async token =>
    {
        Working = true;
        Progress = 0;
        SetStatus("Working");
        RefreshAvailability();
        try { await action(token); }
        catch (OfficialLanguageException ex) { Invalidate(ex.Issue.ToString()); }
        catch (LanguagePackageException ex)
        {
            Invalidate(ex.Issue == LanguagePackageIssue.OfficialConflict ? "Conflict" : "Storage");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Invalidate("Cancelled"); }
        finally { Working = false; RefreshAvailability(); }
    });

    private void Invalidate(string cause)
    {
        _catalog = null;
        RebuildRows();
        SetStatus(cause);
    }

    private void RebuildRows()
    {
        var selectedId = Selection?.Entry.Id;
        Rows = _catalog?.Entries.Select(entry => new OfficialLanguageChoice(entry,
                _localization.Packages.FirstOrDefault(item => item.LanguageId == entry.Id), _service.ApplicationVersion, _localization))
            .OrderBy(item => item.Entry.DisplayName, StringComparer.Create(_localization.Culture, ignoreCase: true)).ToArray() ?? [];
        Selection = Rows.FirstOrDefault(row => row.Entry.Id == selectedId);
    }

    private string Localize(string suffix) => _localization.Get("OfficialLanguages" + suffix);
    private void SetStatus(string suffix) { _status = suffix; OnPropertyChanged(nameof(Status)); }
    private void OnPackagesChanged(object? sender, EventArgs args) { RebuildRows(); OnPropertyChanged(nameof(CurrentLanguage)); }
    private void OnLanguageChanged(object? sender, EventArgs args)
    {
        RebuildRows();
        foreach (var name in new[] { nameof(Heading), nameof(CurrentLanguage), nameof(RefreshLabel), nameof(InstallLabel), nameof(CancelLabel), nameof(Status) })
            OnPropertyChanged(name);
    }

    public void Dispose()
    {
        _localization.LanguageChanged -= OnLanguageChanged;
        _localization.PackagesChanged -= OnPackagesChanged;
        _service.Dispose();
    }
}

public sealed class OfficialLanguageChoice
{
    internal OfficialLanguageEntry Entry { get; }
    internal LanguagePackage? Installed { get; }
    internal bool CanInstall { get; }
    public string Title { get; }
    public string Information { get; }
    public string State { get; }

    internal OfficialLanguageChoice(OfficialLanguageEntry entry, LanguagePackage? installed, Version? version, LocalizationService text)
    {
        (Entry, Installed) = (entry, installed);
        var compatible = entry.IsCompatible(version);
        CanInstall = compatible && (installed is null || installed.PackageVersion < entry.Version);
        Title = text.Format("OfficialLanguagesEntryTitle", entry.NativeName, entry.DisplayName, entry.Id);
        var coverage = entry.Translated is int translated && entry.Total is int total
            ? text.Format("OfficialLanguagesCoverage", translated, total)
            : text.Get("OfficialLanguagesCoverageUnknown");
        Information = text.Format("OfficialLanguagesEntryInfo", entry.Version, entry.Size, entry.Author, coverage);
        var installedState = installed is null ? text.Get("OfficialLanguagesNotInstalled") :
            text.Format(installed.OfficialDigest is null ? "OfficialLanguagesLocalVersion" : "OfficialLanguagesInstalledVersion", installed.PackageVersion);
        State = installedState + " · " + text.Get(!compatible ? "OfficialLanguagesIncompatible" :
            CanInstall && installed is not null ? "OfficialLanguagesUpdateAvailable" : "OfficialLanguagesCompatible");
    }
}

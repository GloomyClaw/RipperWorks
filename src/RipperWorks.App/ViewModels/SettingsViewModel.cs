using System.Collections.ObjectModel;
using System.IO;
using RipperWorks.App.Services;
using RipperWorks.Core;
using RipperWorks.Infrastructure;

namespace RipperWorks.App.ViewModels;

/// <summary>
/// Settings presentation/edit buffer. Not the runtime settings authority.
/// </summary>
public sealed class SettingsViewModel :
    ObservableObject,
    ISettingsGameProfilePresentation,
    IDisposable
{
    private readonly SettingsSession _session;
    private readonly LocalizationService _localization;
    private readonly ThemeService _theme;
    private readonly IUserDialogService _dialogs;
    private readonly IFolderPickerService _folderPicker;
    private readonly SettingsNxmProtocolController _nxmProtocol;
    private readonly SynchronizationContext? _uiContext;
    private readonly ObservableCollection<ChoiceItem> _languageChoices = [];
    private SettingsGameProfileController _game = null!;
    private NexusAccountPresentation? _nexusAccount;
    private string _cyberpunk2077Root;
    private string _libraryRoot;
    private string _downloaderTempRoot;
    private int _concurrentDownloads;
    private NexusBrowserMode _selectedNexusBrowserMode;
    private string _nexusStatus = string.Empty;
    private string _selectedLanguage;
    private string _selectedTheme;
    private string _statusMessage = string.Empty;
    private GameProfileRecord? _currentGameProfile;
    private bool _disposed;

    public SettingsViewModel(
        SettingsSession session,
        LocalizationService localization,
        ThemeService theme,
        IUserDialogService dialogs,
        IFolderPickerService folderPicker,
        IGameOperationsModuleBoundary? gameOperations = null,
        StartupExceptionLogger? logger = null,
        Action<string, string?>? recordSessionEvent = null,
        INxmProtocolRegistration? nxmProtocol = null,
        string? executablePath = null,
        RipperWorks.GameMaintenance.IGameMaintenanceService? maintenanceService = null,
        RipperWorks.GameMaintenance.IGameMaintenanceManagedStateProvider? managedStateProvider = null)
    {
        _session = session;
        _localization = localization;
        _theme = theme;
        _dialogs = dialogs;
        _folderPicker = folderPicker;
        // Capture presentation context at construction (WPF UI thread).
        // SettingsSession never depends on Dispatcher; we marshal here.
        _uiContext = SynchronizationContext.Current;
        _nxmProtocol = new SettingsNxmProtocolController(
            nxmProtocol,
            localization,
            executablePath ?? Environment.ProcessPath ?? string.Empty);
        _currentGameProfile = gameOperations?.CurrentGameProfile;
        var settings = session.Current;
        _cyberpunk2077Root =
            _currentGameProfile?.GameRoot ?? settings.Cyberpunk2077Root;
        _libraryRoot = settings.LibraryRoot;
        _downloaderTempRoot = settings.DownloaderTempRoot;
        _concurrentDownloads = settings.ConcurrentDownloads;
        _selectedNexusBrowserMode = settings.NexusBrowser;
        _selectedLanguage = localization.ResolveLanguage(settings.Language);
        _selectedTheme = settings.Theme;
        BrowseGameCommand = new AsyncRelayCommand(
            () => _game.BrowseGameAsync());
        BrowseLibraryCommand = new RelayCommand(BrowseLibraryFolder);
        BrowseDownloaderTempCommand = new RelayCommand(BrowseDownloaderTempFolder);
        ValidateGameCommand = new AsyncRelayCommand(
            () => _game.ValidateGameAsync(),
            () => _game.CanValidate);
        LaunchGameCommand = new AsyncRelayCommand(
            () => _game.LaunchGameAsync(),
            () => _game.CanLaunch);
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => LanguagePackages?.IsBusy != true);
        NavigateToDiagnosticsCommand = new RelayCommand(
            () => RequestNavigateDiagnostics?.Invoke());
        RegisterNxmCommand = new RelayCommand(
            () => _nxmProtocol.Register(
                value => NexusStatus = value,
                () => OnPropertyChanged(nameof(NxmRegistrationStatus))),
            () => _nxmProtocol.CanRegister);
        UnregisterNxmCommand = new RelayCommand(
            () => _nxmProtocol.Unregister(
                value => NexusStatus = value,
                () => OnPropertyChanged(nameof(NxmRegistrationStatus))),
            () => _nxmProtocol.CanUnregister);
        _game = new SettingsGameProfileController(
            gameOperations,
            this,
            localization,
            dialogs,
            folderPicker,
            logger,
            recordSessionEvent,
            maintenanceService,
            managedStateProvider);
        LanguageChoices = new ReadOnlyObservableCollection<ChoiceItem>(_languageChoices);
        _languageChoices.Add(new(SupportedLanguages.Russian, BuiltInLanguageChoice("Russian")));
        _languageChoices.Add(new(SupportedLanguages.English, BuiltInLanguageChoice("English")));
        RefreshLanguageChoices();
        ThemeChoices =
        [
            new(SupportedThemes.System, _localization.Get("ThemeSystem")),
            new(SupportedThemes.Light, _localization.Get("ThemeLight")),
            new(SupportedThemes.Dark, _localization.Get("ThemeDark"))
        ];
        NexusBrowserChoices =
        [
            new(NexusBrowserMode.Internal, _localization.Get("NexusBrowserInternal")),
            new(NexusBrowserMode.External, _localization.Get("NexusBrowserExternal"))
        ];
        _localization.LanguageChanged += Localization_OnLanguageChanged;
        _localization.PackagesChanged += Localization_OnPackagesChanged;
        _session.SnapshotChanged += OnSessionSnapshotChanged;
    }

    /// <summary>
    /// Raised after the Settings JSON save succeeds.
    /// </summary>
    public event EventHandler<RipperWorksSettings>? SettingsSaved;
    public RipperWorksSettings CurrentSettings => _session.Current;
    public GameProfileRecord? CurrentGameProfile
    {
        get => _currentGameProfile;
        private set => SetProperty(ref _currentGameProfile, value);
    }
    public LocalizationService Localization => _localization;
    public AppUpdateViewModel? AppUpdates { get; private set; }
    internal async Task InitializeAppUpdatesAsync(string dataRoot, CancellationToken token)
    {
        AppUpdates = new AppUpdateViewModel(_localization, dataRoot);
        await AppUpdates.LoadAsync(token);
        OnPropertyChanged(nameof(AppUpdates));
    }

    internal Task StopAppUpdatesAsync() => AppUpdates?.StopAsync() ?? Task.CompletedTask;
    public LanguagePackageSettingsViewModel? LanguagePackages { get; private set; }
    internal void AttachLanguagePackages(LanguagePackageStore store, Func<string?>? pickFile = null,
        IUserDialogService? packageDialogs = null, UpdateWorkGate? updateAdmission = null)
    {
        LanguagePackages?.Dispose();
        LanguagePackages = new LanguagePackageSettingsViewModel(this, store, _session, packageDialogs ?? _dialogs, pickFile, updateAdmission);
        OnPropertyChanged(nameof(LanguagePackages));
    }

    internal Task StopLanguagePackagesAsync() => LanguagePackages?.StopAsync() ?? Task.CompletedTask;
    public object? NexusAccount => _nexusAccount;
    internal void AttachNexusAccount(NexusAccountPresentation account)
    {
        _nexusAccount?.Dispose();
        _nexusAccount = account;
        OnPropertyChanged(nameof(NexusAccount));
    }

    public string Cyberpunk2077Root
    {
        get => _cyberpunk2077Root;
        set
        {
            if (!SetProperty(ref _cyberpunk2077Root, value))
                return;
            _game.ClearValidation();
        }
    }
    public string LibraryRoot
    {
        get => _libraryRoot;
        set
        {
            if (!SetProperty(ref _libraryRoot, value))
                return;
            _game.ClearValidation();
        }
    }
    public string DownloaderTempRoot
    {
        get => _downloaderTempRoot;
        set => SetProperty(ref _downloaderTempRoot, value);
    }
    public int ConcurrentDownloads
    {
        get => _concurrentDownloads;
        set => SetProperty(ref _concurrentDownloads, Math.Clamp(value, 1, 8));
    }
    public NexusBrowserMode SelectedNexusBrowserMode
    {
        get => _selectedNexusBrowserMode;
        set => SetProperty(ref _selectedNexusBrowserMode, value);
    }
    public string NexusStatus
    {
        get => _nexusStatus;
        private set => SetProperty(ref _nexusStatus, value);
    }
    public string SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (value is null || !_localization.IsAvailable(value))
                return;
            SetProperty(ref _selectedLanguage, value);
        }
    }
    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !SupportedThemes.IsSupported(value))
                return;
            SetProperty(ref _selectedTheme, value);
        }
    }
    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public IReadOnlyList<ChoiceItem> LanguageChoices { get; }
    public IReadOnlyList<ChoiceItem> ThemeChoices { get; private set; } = [];
    public IReadOnlyList<NexusBrowserModeChoice> NexusBrowserChoices { get; private set; } = [];

    public string Header => _localization.Get("Settings");
    public string PathsSectionLabel => _localization.Get("PathsSection");
    public string InterfaceSectionLabel => _localization.Get("InterfaceSection");
    public string NexusSectionLabel => _localization.Get("NexusSection");
    public string DownloaderTempFolderLabel => _localization.Get("DownloaderTempFolder");
    public string ConcurrentDownloadsLabel => _localization.Get("ConcurrentDownloads");
    public string NexusBrowserLabel => _localization.Get("NexusBrowserLabel");
    public string NxmHandlerLabel => _localization.Get("NxmHandler");
    public string RegisterNxmLabel => _localization.Get("RegisterNxm");
    public string UnregisterNxmLabel => _localization.Get("UnregisterNxm");
    public string NxmRegistrationStatus => _nxmProtocol.RegistrationStatus;
    public string GameFolderLabel => _localization.Get("GameFolder");
    public string LibraryFolderLabel => _localization.Get("LibraryFolder");
    public string LanguageLabel => _localization.Get("Language");
    public string ThemeLabel => _localization.Get("Theme");
    public string BrowseLabel => _localization.Get("Browse");
    public string SaveLabel => _localization.Get("Save");
    public string ValidateGameLabel => _localization.Get("ValidateGame");
    public string LaunchGameLabel => _localization.Get("LaunchGame");
    public string GameValidationStatus => _game.GameValidationStatus;
    public string GameFolderCheck => _game.GameFolderCheck;
    public string ExecutableCheck => _game.ExecutableCheck;
    public string WriteAccessCheck => _game.WriteAccessCheck;
    public string CleanModsCheck => _game.CleanModsCheck;
    public string GameValidationShortStatus => _game.GameValidationShortStatus;
    public string GameRootDisplay => _game.GameRootDisplay;
    public string GameFolderStateValue => _game.GameFolderStateValue;
    public string ExecutableStateValue => _game.ExecutableStateValue;
    public string WriteAccessStateValue => _game.WriteAccessStateValue;
    public string ForeignModsStateValue => _game.ForeignModsStateValue;
    public string ProfileStateValue => _game.ProfileStateValue;
    public string LastValidationValue => _game.LastValidationValue;

    public bool IsForeignModsWarningVisible => _game.IsForeignModsWarningVisible;
    public string ForeignModsWarningHeading => _localization.Get("SettingsForeignModsWarningHeading");
    public string ForeignModsWarningMessage => _localization.Get("SettingsForeignModsWarningMessage");
    public string GoToDiagnosticsLabel => _localization.Get("SettingsGoToDiagnostics");

    public Action? RequestNavigateDiagnostics { get; set; }
    public RelayCommand NavigateToDiagnosticsCommand { get; }

    public AsyncRelayCommand BrowseGameCommand { get; }
    public RelayCommand BrowseLibraryCommand { get; }
    public RelayCommand BrowseDownloaderTempCommand { get; }
    public AsyncRelayCommand ValidateGameCommand { get; }
    public AsyncRelayCommand LaunchGameCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }
    public RelayCommand RegisterNxmCommand { get; }
    public RelayCommand UnregisterNxmCommand { get; }

    public Task InitializeDownloaderSettingsAsync()
    {
        OnPropertyChanged(nameof(NxmRegistrationStatus));
        return Task.CompletedTask;
    }

    public void RefreshLaunchAvailability() =>
        LaunchGameCommand.NotifyCanExecuteChanged();

    public async Task SaveAsync()
    {
        if (LanguagePackages?.IsBusy == true)
            return;
        var normalizedGameRoot = SettingsSaveFlow.NormalizeOptionalPath(Cyberpunk2077Root);
        var normalizedLibraryRoot = SettingsSaveFlow.NormalizeOptionalPath(LibraryRoot);

        if (!string.IsNullOrWhiteSpace(normalizedLibraryRoot) &&
            !Directory.Exists(normalizedLibraryRoot))
        {
            if (!_dialogs.Confirm(
                    _localization.Get("CreateLibrary"),
                    _localization.Get("CreateLibraryTitle")))
                return;
            Directory.CreateDirectory(normalizedLibraryRoot);
        }

        string targetGameRoot;
        if (string.IsNullOrWhiteSpace(normalizedGameRoot))
        {
            targetGameRoot = string.Empty;
        }
        else if (_game.HasOperations)
        {
            var savedProfile = await _game.ValidateAndSaveGameProfileAsync(
                normalizedGameRoot,
                normalizedLibraryRoot).ConfigureAwait(true);
            if (savedProfile is null)
            {
                // Validation or profile persistence failed; keep edit buffer as is.
                return;
            }
            targetGameRoot = savedProfile.GameRoot;
        }
        else
        {
            targetGameRoot = normalizedGameRoot;
        }

        await SettingsSaveFlow.SaveAsync(
            _session,
            _localization,
            _theme,
            _dialogs,
            targetGameRoot,
            normalizedLibraryRoot,
            DownloaderTempRoot,
            ConcurrentDownloads,
            SelectedNexusBrowserMode,
            SelectedLanguage,
            SelectedTheme,
            ApplySnapshotToBuffer,
            value => StatusMessage = value,
            settings => SettingsSaved?.Invoke(this, settings)).ConfigureAwait(true);
    }

    private void OnSessionSnapshotChanged(
        object? sender,
        RipperWorksSettings snapshot)
    {
        if (_disposed)
            return;
        if (_uiContext is null ||
            ReferenceEquals(SynchronizationContext.Current, _uiContext))
        {
            ApplySnapshotToBuffer(snapshot);
            return;
        }

        _uiContext.Post(
            static state =>
            {
                var (vm, snap) = ((SettingsViewModel, RipperWorksSettings))state!;
                if (!vm._disposed)
                    vm.ApplySnapshotToBuffer(snap);
            },
            (this, snapshot));
    }

    private void BrowseLibraryFolder()
    {
        var selected = _folderPicker.Pick(
            _localization.Get("SelectLibraryFolder"),
            LibraryRoot);
        if (selected is not null)
            LibraryRoot = selected;
    }

    private void BrowseDownloaderTempFolder()
    {
        var selected = _folderPicker.Pick(
            _localization.Get("SelectDownloaderTempFolder"),
            DownloaderTempRoot);
        if (selected is not null)
            DownloaderTempRoot = selected;
    }

    private void ApplySnapshotToBuffer(RipperWorksSettings settings)
    {
        Cyberpunk2077Root = settings.Cyberpunk2077Root;
        LibraryRoot = settings.LibraryRoot;
        DownloaderTempRoot = settings.DownloaderTempRoot;
        ConcurrentDownloads = settings.ConcurrentDownloads;
        SelectedNexusBrowserMode = settings.NexusBrowser;
        SelectedLanguage = _localization.ResolveLanguage(settings.Language);
        SelectedTheme = settings.Theme;
    }

    private void RefreshChoices()
    {
        LanguageChoices[0].Display = BuiltInLanguageChoice("Russian");
        LanguageChoices[1].Display = BuiltInLanguageChoice("English");
        foreach (var choice in LanguageChoices.Skip(2))
            choice.Display = PackageChoice(_localization.Packages.Single(package => package.LanguageId == choice.Value));
        foreach (var choice in ThemeChoices)
        {
            if (choice.Value == SupportedThemes.System)
                choice.Display = _localization.Get("ThemeSystem");
            else if (choice.Value == SupportedThemes.Light)
                choice.Display = _localization.Get("ThemeLight");
            else if (choice.Value == SupportedThemes.Dark)
                choice.Display = _localization.Get("ThemeDark");
        }
        foreach (var choice in NexusBrowserChoices)
        {
            if (choice.Value == NexusBrowserMode.Internal)
                choice.Display = _localization.Get("NexusBrowserInternal");
            else if (choice.Value == NexusBrowserMode.External)
                choice.Display = _localization.Get("NexusBrowserExternal");
        }
    }

    private void RefreshLanguageChoices()
    {
        // Move the selection to the remaining choice before removing its old item.
        if (!_localization.IsAvailable(_selectedLanguage))
            SelectedLanguage = _localization.CurrentLanguage;
        for (var index = _languageChoices.Count - 1; index >= 2; index--)
            if (!_localization.IsAvailable(_languageChoices[index].Value))
                _languageChoices.RemoveAt(index);

        var position = 2;
        foreach (var package in _localization.Packages.OrderBy(package => package.LanguageId, StringComparer.Ordinal))
        {
            if (position < _languageChoices.Count && _languageChoices[position].Value == package.LanguageId)
                _languageChoices[position].Display = PackageChoice(package);
            else
                _languageChoices.Insert(position, new ChoiceItem(package.LanguageId, PackageChoice(package)));
            position++;
        }
        OnPropertyChanged(nameof(SelectedLanguage));
    }

    private string BuiltInLanguageChoice(string key) =>
        _localization.Format("LanguagePackageBuiltInLabel", _localization.Get(key));

    private string PackageChoice(LanguagePackage package) =>
#if RW_LANGUAGES_ONLINE
        _localization.Format("OfficialLanguagesInstalledChoice", package.DisplayName, package.LanguageId, package.PackageVersion);
#else
        _localization.Format("LanguagePackageChoice", package.DisplayName, package.LanguageId);
#endif

    private void Localization_OnPackagesChanged(object? sender, EventArgs args) => RefreshLanguageChoices();

    private void RefreshLocalizedProperties()
    {
        foreach (var name in LocalizedPropertyNames)
            OnPropertyChanged(name);
        RefreshValidationProperties();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        LanguagePackages?.Dispose();
        _localization.PackagesChanged -= Localization_OnPackagesChanged;
        _localization.LanguageChanged -= Localization_OnLanguageChanged;
        _session.SnapshotChanged -= OnSessionSnapshotChanged;
        _nexusAccount?.Dispose();
        SettingsSaved = null;
    }

    GameProfileRecord? ISettingsGameProfilePresentation.CurrentGameProfile
    {
        get => CurrentGameProfile;
        set => CurrentGameProfile = value;
    }

    Action? ISettingsGameProfilePresentation.RequestNavigateDiagnostics =>
        RequestNavigateDiagnostics;

    void ISettingsGameProfilePresentation.SetGameStatus(string value) =>
        StatusMessage = value;

    void ISettingsGameProfilePresentation.NotifyGameValidationChanged() =>
        RefreshValidationProperties();

    void ISettingsGameProfilePresentation.NotifyGameLaunchChanged() =>
        LaunchGameCommand.NotifyCanExecuteChanged();

    private void Localization_OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;
        RefreshChoices();
        RefreshLocalizedProperties();
    }

    private void RefreshValidationProperties()
    {
        foreach (var name in ValidationPropertyNames)
            OnPropertyChanged(name);
    }

    private static readonly string[] LocalizedPropertyNames =
    [
        nameof(Header), nameof(PathsSectionLabel), nameof(InterfaceSectionLabel),
        nameof(NexusSectionLabel), nameof(DownloaderTempFolderLabel),
        nameof(ConcurrentDownloadsLabel), nameof(NexusBrowserLabel),
        nameof(NxmHandlerLabel), nameof(RegisterNxmLabel),
        nameof(UnregisterNxmLabel), nameof(NxmRegistrationStatus),
        nameof(GameFolderLabel), nameof(LibraryFolderLabel),
        nameof(LanguageLabel), nameof(ThemeLabel), nameof(BrowseLabel),
        nameof(SaveLabel), nameof(ValidateGameLabel),
        nameof(LaunchGameLabel), nameof(ForeignModsWarningHeading),
        nameof(ForeignModsWarningMessage), nameof(GoToDiagnosticsLabel)
    ];

    private static readonly string[] ValidationPropertyNames =
    [
        nameof(GameValidationStatus), nameof(GameFolderCheck),
        nameof(ExecutableCheck), nameof(WriteAccessCheck),
        nameof(CleanModsCheck), nameof(GameValidationShortStatus),
        nameof(GameRootDisplay), nameof(GameFolderStateValue),
        nameof(ExecutableStateValue), nameof(WriteAccessStateValue),
        nameof(ForeignModsStateValue), nameof(ProfileStateValue),
        nameof(LastValidationValue), nameof(IsForeignModsWarningVisible),
        nameof(ForeignModsWarningHeading), nameof(ForeignModsWarningMessage),
        nameof(GoToDiagnosticsLabel)
    ];
}

public sealed class NexusBrowserModeChoice : ObservableObject
{
    private string _display;

    public NexusBrowserMode Value { get; }
    public string Display
    {
        get => _display;
        set => SetProperty(ref _display, value);
    }

    public NexusBrowserModeChoice(NexusBrowserMode value, string display)
    {
        Value = value;
        _display = display;
    }
}

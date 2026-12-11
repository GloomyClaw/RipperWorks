using System.Collections.ObjectModel;
using System.Windows.Input;
using RipperWorks.App.Services;
using RipperWorks.Core;
using RipperWorks.Downloader;

namespace RipperWorks.App.ViewModels;

public enum NexusPanelTab { CurrentMod, Shortlist }

public sealed class NexusBrowserPanelViewModel : ObservableObject, IDisposable
{
    private readonly IShortlistStore _shortlistStore = null!;
    private readonly INexusModLocalStateService _localStateService = null!;
    private readonly LocalizationService _localization = null!;
    private readonly Action<string> _requestNavigate = null!;
    private readonly INexusApiClient? _nexusApi;
    private readonly INexusRequirementRelationsService? _requirementRelationsService;
    private readonly INexusRequirementRefreshService? _requirementRefreshService;
    private readonly Action<NexusModIdentity>? _requestNavigateDownloads;
    private readonly SemaphoreSlim _shortlistGate = new(1, 1);
    private readonly SemaphoreSlim _requirementsGate = new(1, 1);
    private readonly HashSet<(string Game, long Mod)> _maskedShortlistMetadata = [];
    private readonly Dictionary<NexusModIdentity, NexusAdultContentAccess> _refusedRequirements = [];

    private NexusPanelTab _selectedTab = NexusPanelTab.CurrentMod;
    private NexusPageContext? _currentPageContext;
    private NexusModMetadata? _currentMetadata;
    private readonly NexusBrowserProtectedDisplay _protectedDisplay;
    private bool _knownAdultFailure;
    private bool _isCurrentModShortlisted;
    private string _currentModTitle = string.Empty, _currentModSubtitle = string.Empty;
    private string? _currentModAuthor, _currentModVersion, _currentModCategory, _metadataErrorText, _requirementsErrorText, _shortlistOperationErrorText, _installedVersion, _localVersionsText, _localStatusText;
    private bool _isMetadataLoading, _isRequirementsLoading, _isRequirementsAmbiguous, _isInDownloader, _isDownloaded, _isInLibrary, _isInstalled, _isDisposed;
    private string? _metadataFailureKey;
    private NexusApiReadFailure? _metadataRestriction;
    private string? _operationFailureKey;
    private bool _hasCompleteRequirements;
    private bool _hasAccountRequirements;
    private bool _shortlistLoaded;
    private bool _hasScopedRequirementOutcome, _publicRequirementsAmbiguous;
    private NexusRequirementRelations? _protectedRequirementsFallback;
    private (string Domain, long ModId)? _shortlistAuthorizedResource;
    private long _currentContextGeneration, _metadataGeneration, _localStateQueryGeneration, _requirementsQueryGeneration, _shortlistLoadGeneration;
    private CancellationToken _sessionCancellation;
    private bool? _canReadDisplay;
    private CancellationTokenSource _pageCancellation = new();
    private Task? _metadataRead, _requirementsRead, _permissionRead, _localRead;
    private CancellationTokenSource? _shortlistDisplayCancellation;
    private Task? _shortlistDisplayRead;
    private CancellationTokenRegistration _ordinaryWatch;
    private CancellationToken _ordinaryAccess;

    public NexusBrowserPanelViewModel(
        IShortlistStore shortlistStore, INexusModLocalStateService localStateService, LocalizationService localization, Action<string> requestNavigate,
        INexusApiClient? nexusApi = null, INexusRequirementRelationsService? requirementRelationsService = null, INexusRequirementRefreshService? requirementRefreshService = null,
        Action<NexusModIdentity>? requestNavigateDownloads = null)
    {
        _shortlistStore = shortlistStore ?? throw new ArgumentNullException(nameof(shortlistStore));
        _localStateService = localStateService ?? throw new ArgumentNullException(nameof(localStateService));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _requestNavigate = requestNavigate ?? throw new ArgumentNullException(nameof(requestNavigate));
        _nexusApi = nexusApi;
        _requirementRelationsService = requirementRelationsService; _requirementRefreshService = requirementRefreshService;
        _requestNavigateDownloads = requestNavigateDownloads;
        _protectedDisplay = new(OnProtectedRevoked);

        SelectCurrentModTabCommand = new RelayCommand(() => { SelectedTab = NexusPanelTab.CurrentMod; StopShortlistDisplayRead(); });
        SelectShortlistTabCommand = new RelayCommand(() => { SelectedTab = NexusPanelTab.Shortlist; ActivateShortlistDisplay(); });
        ToggleShortlistCommand = new AsyncRelayCommand(ToggleShortlistAsync, () => CanToggleShortlist);
        RefreshRequirementsCommand = new AsyncRelayCommand(RefreshRequirementsAsync);
        AddCurrentModToDownloadsCommand = new AsyncRelayCommand(AddCurrentModToDownloadsAsync, () => CanAddToCurrentModDownloads);
        OpenCurrentModInDownloadsCommand = new RelayCommand(OpenCurrentModInDownloads, () => CanOpenCurrentModInDownloads);

        _localization.LanguageChanged += Localization_OnLanguageChanged;
        _ = LoadShortlistAsync();
    }

    public NexusBrowserPanelViewModel(
        IShortlistStore shortlistStore,
        INexusModLocalStateService localStateService,
        LocalizationService localization,
        Action<string> requestNavigate,
        INexusRequirementRelationsService relationsService,
        INexusRequirementRefreshService? requirementRefreshService = null,
        Action<NexusModIdentity>? requestNavigateDownloads = null)
        : this(
            shortlistStore,
            localStateService,
            localization,
            requestNavigate,
            null,
            relationsService,
            requirementRefreshService,
            requestNavigateDownloads)
    {
    }

    public ObservableCollection<ShortlistEntryItemViewModel> ShortlistItems { get; } = [];
    public ObservableCollection<NexusBrowserRequirementItemViewModel> ForwardRequirements { get; } = [];
    public ObservableCollection<NexusBrowserRequirementItemViewModel> ReverseRequirements { get; } = [];

    public NexusPanelTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!SetProperty(ref _selectedTab, value)) return;
            OnPropertyChanged(nameof(IsCurrentModTabSelected));
            OnPropertyChanged(nameof(IsShortlistTabSelected));
        }
    }
    public bool IsCurrentModTabSelected => SelectedTab == NexusPanelTab.CurrentMod;
    public bool IsShortlistTabSelected => SelectedTab == NexusPanelTab.Shortlist;
    public string CurrentModTabHeader => _localization.Get("NexusBrowserPanelCurrentMod");
    public string ShortlistTabHeader => string.Format(_localization.Get("NexusBrowserPanelShortlistCount"), ShortlistItems.Count);
    public string LocalStatusHeader => _localization.Get("NexusBrowserPanelLocalStatus");
    public bool HasActiveModContext => _currentPageContext is not null;
    public string NoModMessage => _localization.Get("NexusBrowserPanelNoModSelected");
    public string EmptyShortlistMessage => _localization.Get("NexusBrowserPanelEmptyShortlist");
    public bool IsShortlistEmpty => ShortlistItems.Count == 0;

    public string CurrentModTitle { get => _currentModTitle; private set => SetProperty(ref _currentModTitle, value); }
    public string CurrentModSubtitle { get => _currentModSubtitle; private set => SetProperty(ref _currentModSubtitle, value); }
    public string? CurrentModAuthor { get => _currentModAuthor; private set { if (SetProperty(ref _currentModAuthor, value)) OnPropertyChanged(nameof(HasAnyMetadata)); } }
    public string? CurrentModVersion { get => _currentModVersion; private set { if (SetProperty(ref _currentModVersion, value)) OnPropertyChanged(nameof(HasAnyMetadata)); } }
    public string? CurrentModCategory { get => _currentModCategory; private set { if (SetProperty(ref _currentModCategory, value)) OnPropertyChanged(nameof(HasAnyMetadata)); } }
    public bool HasAnyMetadata => !string.IsNullOrEmpty(CurrentModAuthor) || !string.IsNullOrEmpty(CurrentModVersion) || !string.IsNullOrEmpty(CurrentModCategory);

    public bool IsMetadataLoading { get => _isMetadataLoading; private set => SetProperty(ref _isMetadataLoading, value); }
    public string? MetadataErrorText { get => _metadataErrorText; private set { if (SetProperty(ref _metadataErrorText, value)) OnPropertyChanged(nameof(HasMetadataError)); } }
    public bool HasMetadataError => !string.IsNullOrEmpty(MetadataErrorText);
    public bool HasContentRestriction => _protectedDisplay.Root is not null || _knownAdultFailure ||
        NexusFailurePresentation.IsContentRestriction(_metadataRestriction);
    public bool HasCurrentModAdultBadge => _protectedDisplay.Root is not null || _knownAdultFailure ||
        NexusFailurePresentation.IsKnownAdult(_metadataRestriction);
    public string CurrentModAdultBadgeText => _localization.Get("NexusAdultAgeBadge");
    public bool ShowAddCurrentModToDownloads => CanAddToCurrentModDownloads ||
        HasActiveModContext && HasContentRestriction && !RootFileActionsAllowed;
    public string? CurrentModDownloadRestriction => HasContentRestriction && !RootFileActionsAllowed ? MetadataErrorText : null;

    public string ForwardRequirementsHeader => _hasAccountRequirements
        ? string.Format(_localization.Get("NexusRequirementsSessionOnly"), ForwardRequirements.Count)
        : _hasCompleteRequirements
        ? string.Format(_localization.Get("NexusBrowserPanelRequirements"), ForwardRequirements.Count)
        : _localization.Get("NexusRequirementsUnconfirmed");
    public string ReverseRequirementsHeader => string.Format(_localization.Get("NexusBrowserPanelRequiredBy"), ReverseRequirements.Count);
    public bool HasForwardRequirements => ForwardRequirements.Count > 0;
    public bool HasReverseRequirements => ReverseRequirements.Count > 0;
    public bool HasAnyRequirements => HasForwardRequirements;
    public bool HasConfirmedNoRequirements => _hasCompleteRequirements && !HasForwardRequirements &&
        !IsRequirementsAmbiguous && !IsRequirementsLoading && !HasRequirementsError;
    public bool IsRequirementsAmbiguous => _isRequirementsAmbiguous;
    public string AmbiguousRequirementsMessage => _localization.Get("NexusBrowserPanelRequirementsAmbiguous");
    public string NoRequirementsMessage => _localization.Get("NexusBrowserPanelNoRequirements");

    public bool IsRequirementsLoading { get => _isRequirementsLoading; private set { if (SetProperty(ref _isRequirementsLoading, value)) OnPropertyChanged(nameof(HasConfirmedNoRequirements)); } }
    public string? RequirementsErrorText { get => _requirementsErrorText; private set { if (SetProperty(ref _requirementsErrorText, value)) { OnPropertyChanged(nameof(HasRequirementsError)); OnPropertyChanged(nameof(HasConfirmedNoRequirements)); } } }
    public bool HasRequirementsError => !string.IsNullOrEmpty(RequirementsErrorText);

    public string? ShortlistOperationErrorText { get => _shortlistOperationErrorText; private set { if (SetProperty(ref _shortlistOperationErrorText, value)) OnPropertyChanged(nameof(HasShortlistOperationError)); } }
    public bool HasShortlistOperationError => !string.IsNullOrEmpty(ShortlistOperationErrorText);

    public bool IsCurrentModShortlisted { get => _isCurrentModShortlisted; private set { if (SetProperty(ref _isCurrentModShortlisted, value)) { OnPropertyChanged(nameof(ShortlistButtonText)); ((AsyncRelayCommand)ToggleShortlistCommand).NotifyCanExecuteChanged(); } } }
    public string ShortlistButtonText => IsCurrentModShortlisted ? _localization.Get("NexusBrowserPanelRemoveFromShortlist") : _localization.Get("NexusBrowserPanelAddToShortlist");

    public bool IsInDownloader { get => _isInDownloader; private set => SetProperty(ref _isInDownloader, value); }
    public bool IsDownloaded { get => _isDownloaded; private set => SetProperty(ref _isDownloaded, value); }
    public bool IsInLibrary { get => _isInLibrary; private set => SetProperty(ref _isInLibrary, value); }
    public bool IsInstalled { get => _isInstalled; private set => SetProperty(ref _isInstalled, value); }
    public string? InstalledVersion { get => RootActionsAllowed ? _installedVersion : null; private set => SetProperty(ref _installedVersion, value); }
    public string? LocalVersionsText { get => RootActionsAllowed ? _localVersionsText : null; private set => SetProperty(ref _localVersionsText, value); }
    public string? LocalStatusText { get => !RootActionsAllowed && IsInstalled ? _localization.Get("NexusBrowserPanelInstalled") : _localStatusText; private set => SetProperty(ref _localStatusText, value); }

    private bool RootActionsAllowed => _nexusApi is null || (_currentMetadata is not null &&
        !_sessionCancellation.IsCancellationRequested && !_ordinaryAccess.IsCancellationRequested);
    private bool HasCurrentProtectedRoot => _protectedDisplay.Root?.IsCurrent() == true &&
        !_sessionCancellation.IsCancellationRequested;
    private bool RootFileActionsAllowed => RootActionsAllowed || HasCurrentProtectedRoot && _protectedDisplay.Root!.HasVerifiedFiles;
    private bool CanToggleShortlist => !_isDisposed && HasActiveModContext &&
        (RootActionsAllowed || HasCurrentProtectedRoot || IsCurrentModShortlisted);
    public bool CanAddToCurrentModDownloads => RootFileActionsAllowed && HasActiveModContext && !IsInDownloader && !IsDownloaded && !IsInLibrary && !IsInstalled && !_isDisposed;
    public bool CanOpenCurrentModInDownloads => RootFileActionsAllowed && HasActiveModContext && IsInDownloader && !_isDisposed;
    public bool HasCurrentModDownloaderAction => CanAddToCurrentModDownloads || CanOpenCurrentModInDownloads;
    public string CurrentModDownloaderActionText => CanOpenCurrentModInDownloads ? _localization.Get("NexusBrowserPanelOpenInDownloads") : _localization.Get("NexusBrowserPanelAddToDownloads");

    public ICommand SelectCurrentModTabCommand { get; }
    public ICommand SelectShortlistTabCommand { get; }
    public ICommand ToggleShortlistCommand { get; }
    public ICommand RefreshRequirementsCommand { get; }
    public ICommand AddCurrentModToDownloadsCommand { get; }
    public ICommand OpenCurrentModInDownloadsCommand { get; }

    public void SetCurrentPageContext(NexusPageContext? context)
    {
        if (_isDisposed) return;
        if (context is not null && _currentPageContext is { } previous &&
            previous.NexusModId == context.NexusModId &&
            string.Equals(previous.GameDomain, context.GameDomain, StringComparison.OrdinalIgnoreCase))
            return;
        ReplacePageCancellation();
        var contextGen = Interlocked.Increment(ref _currentContextGeneration);
        var metadataGen = Interlocked.Increment(ref _metadataGeneration);
        var localStateGen = Interlocked.Increment(ref _localStateQueryGeneration);
        var reqGen = Interlocked.Increment(ref _requirementsQueryGeneration);
        _currentPageContext = context;
        ShowOperationFailure(null);
        OnPropertyChanged(nameof(HasActiveModContext));

        if (context is null) { ClearCurrentModState(); return; }

        ClearMetadataAndRequirements();
        ClearLocalState();

        var existing = ShortlistItems.FirstOrDefault(i =>
            i.NexusModId == context.NexusModId &&
            string.Equals(i.GameDomain, context.GameDomain, StringComparison.OrdinalIgnoreCase));

        IsCurrentModShortlisted = existing is not null;
        UpdateCurrentModMetadataPresentation();

        var navigation = _pageCancellation.Token;
        _localRead = RefreshCurrentModLocalStateAsync(context, localStateGen, navigation);
        _metadataRead = FetchModMetadataAsync(context, metadataGen, navigation);
        _requirementsRead = FetchModRequirementsAsync(context, contextGen, reqGen, navigation);
    }

    internal void RevalidateCurrentMetadata()
    {
        (_nexusApi as NexusApiClient)?.ResetDisplayAccess();
        ReloadCurrentMetadata();
    }

    private void ReloadCurrentMetadata()
    {
        if (_isDisposed || _currentPageContext is not { } context || _nexusApi is null)
            return;
        ReplacePageCancellation();
        var generation = Interlocked.Increment(ref _metadataGeneration);
        _currentMetadata = null;
        _ordinaryWatch.Dispose();
        _protectedDisplay.Clear(ForwardRequirements);
        ClearProtectedRequirements();
        if (_metadataRestriction == NexusApiReadFailure.AdultPreferenceDisabled)
            _metadataRestriction = NexusApiReadFailure.Restricted;
        _metadataFailureKey = null;
        MetadataErrorText = null;
        ShowOperationFailure(null);
        UpdateCurrentModMetadataPresentation();
        _metadataRead = FetchModMetadataAsync(context, generation, _pageCancellation.Token);
    }

    internal void RevalidateRestrictedMetadata()
    {
        if (_protectedDisplay.Root is { } root && !root.IsCurrent())
            OnProtectedRevoked();
    }

    internal void OnAuthorizationChanged(CancellationToken session, bool canRead = true)
    {
        if (_isDisposed || _sessionCancellation == session && _canReadDisplay == canRead)
            return;
        _canReadDisplay = canRead;
        _sessionCancellation = session;
        StopShortlistDisplayRead();
        foreach (var item in ShortlistItems) item.ClearProtectedDisplay();
        if (_nexusApi is NexusApiClient api)
        {
            api.OnDisplaySessionChanged(session);
            if (canRead)
                _permissionRead = ObservePermissionAsync(api, session);
            else
                api.ResetDisplayAccess();
        }
        Interlocked.Increment(ref _requirementsQueryGeneration);
        IsRequirementsLoading = false;
        if (_hasAccountRequirements)
        {
            ApplyRequirements(new(new(null, [], 0), new(null, [], 0)));
            RequirementsErrorText = null;
        }
        else if (_hasScopedRequirementOutcome)
        {
            _hasScopedRequirementOutcome = false;
            _isRequirementsAmbiguous = _publicRequirementsAmbiguous;
            RequirementsErrorText = null;
            OnPropertyChanged(nameof(IsRequirementsAmbiguous));
            OnPropertyChanged(nameof(HasConfirmedNoRequirements));
        }
        ReloadCurrentMetadata();
        if (_currentPageContext is { } context)
            _requirementsRead = FetchModRequirementsAsync(context, Volatile.Read(ref _currentContextGeneration),
                Volatile.Read(ref _requirementsQueryGeneration), _pageCancellation.Token);
        if (IsShortlistTabSelected) ActivateShortlistDisplay();
    }

    private static async Task ObservePermissionAsync(NexusApiClient api, CancellationToken session)
    {
        try { await api.PrimeDisplayPreferenceAsync(session); }
        catch (Exception failure) when (failure is NexusApiReadException or NexusAuthenticatedFeatureUnavailableException
            or OperationCanceledException) { /* Initial state stays restricted until confirmed. */ }
    }

    private void ReplacePageCancellation()
    {
        _pageCancellation.Cancel();
        _pageCancellation.Dispose();
        _pageCancellation = CancellationTokenSource.CreateLinkedTokenSource(_sessionCancellation);
    }

    private async Task FetchModMetadataAsync(NexusPageContext context, long metadataGen, CancellationToken navigation)
    {
        if (_nexusApi is null || _isDisposed) return;
        var product = _nexusApi as NexusApiClient;
        try
        {
            IsMetadataLoading = true;
            MetadataErrorText = null;
            _metadataFailureKey = null;

            var response = product is not null
                ? await product.GetModDisplayAsync(context.GameDomain, context.NexusModId, navigation)
                : new NexusModDisplaySnapshot(await _nexusApi.GetModMetadataOnlyAsync(
                    context.GameDomain, context.NexusModId, navigation));
            if (!IsCurrentMetadata(metadataGen)) return;
            var metadata = response.Metadata;

            if (metadata.ModId != context.NexusModId ||
                !string.Equals(metadata.GameDomain, context.GameDomain, StringComparison.OrdinalIgnoreCase))
                throw new NexusApiReadException(NexusApiReadFailure.InvalidResponse);
            if (!response.IsCurrent())
                throw new NexusApiReadException(NexusApiReadFailure.Restricted, isKnownAdult: response.IsAdult);
            if (response.IsAdult)
            {
                PublishProtectedRoot(context, response);
                IsMetadataLoading = false;
                await LoadRootFileReadinessAsync(product!, context, response, metadataGen, navigation);
                return;
            }
            _metadataRestriction = null;
            _knownAdultFailure = false;
            if (NexusGameIdentityBridge.TryGetNexusGameId(context.GameDomain, out var gameId))
                _refusedRequirements.Remove(new(gameId, context.NexusModId));
            _currentMetadata = metadata;
            _ordinaryAccess = response.Revocation;
            _ordinaryWatch.Dispose();
            _ordinaryWatch = NexusBrowserProtectedDisplay.Watch(response.Revocation, () =>
            {
                if (!_isDisposed && ReferenceEquals(_currentMetadata, metadata))
                    ApplyMetadataFailure(context, new NexusApiReadException(NexusApiReadFailure.UnknownClassification));
            });
            UpdateCurrentModMetadataPresentation();

            await _shortlistGate.WaitAsync();
            try
            {
                if (!IsCurrentMetadata(metadataGen) || !ReferenceEquals(_currentMetadata, metadata) || !response.IsCurrent()) return;
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(navigation, response.Revocation);
                var isStillShortlisted = await _shortlistStore.ContainsAsync(context.GameDomain, context.NexusModId, lifetime.Token);
                if (!IsCurrentMetadata(metadataGen) || !ReferenceEquals(_currentMetadata, metadata) || !response.IsCurrent()) return;
                if (isStillShortlisted)
                {
                    await _shortlistStore.AddAsync(
                        context.GameDomain,
                        context.NexusModId,
                        metadata.Name,
                        metadata.Author,
                        metadata.Version,
                        cancellationToken: lifetime.Token);
                    if (IsCurrentMetadata(metadataGen) && ReferenceEquals(_currentMetadata, metadata))
                    {
                        _maskedShortlistMetadata.Remove(ShortlistIdentity(context.GameDomain, context.NexusModId));
                        await LoadShortlistAsync();
                    }
                }
            }
            finally { _shortlistGate.Release(); }
        }
        catch (Exception error)
        {
            if (!navigation.IsCancellationRequested && IsCurrentMetadata(metadataGen))
            {
                ApplyMetadataFailure(context, error);
            }
        }
        finally
        {
            if (IsCurrentMetadata(metadataGen))
                IsMetadataLoading = false;
        }
    }

    private bool IsCurrentMetadata(long generation) => !_isDisposed && !_sessionCancellation.IsCancellationRequested &&
        generation == Volatile.Read(ref _metadataGeneration);

    private async Task LoadRootFileReadinessAsync(NexusApiClient product, NexusPageContext context,
        NexusModDisplaySnapshot snapshot, long metadataGen, CancellationToken navigation)
    {
        string? hint = null;
        try { await product.VerifyProtectedFileActionAsync(context.GameDomain, context.NexusModId, navigation); }
        catch (Exception error) when (error is NexusApiReadException or NexusAuthenticatedFeatureUnavailableException
            or OperationCanceledException) { hint = "NexusReadAdultFilesUnverified"; }
        if (!IsCurrentMetadata(metadataGen) || navigation.IsCancellationRequested ||
            !ReferenceEquals(snapshot, _protectedDisplay.Root) || !snapshot.IsCurrent())
            return;
        if (hint is null)
            _protectedDisplay.MarkFileReady(snapshot);
        _metadataFailureKey = hint;
        MetadataErrorText = hint is null ? null : _localization.Get(hint);
        NotifyCurrentModDownloaderStateChanged();
    }

    private void ApplyMetadataFailure(NexusPageContext context, Exception error)
    {
        if (error is NexusApiReadException api && NexusFailurePresentation.IsContentRestriction(api))
        {
            _knownAdultFailure |= api.IsKnownAdult;
            _metadataRestriction = api.Reason;
        }
        _metadataFailureKey = NexusFailurePresentation.Key(error);
        MetadataErrorText = _localization.Get(_metadataFailureKey);
        if (!HasContentRestriction)
            return;
        _protectedDisplay.Clear(ForwardRequirements);
        ClearProtectedRequirements();
        _currentMetadata = null;
        if (NexusGameIdentityBridge.TryGetNexusGameId(context.GameDomain, out var gameId))
            RememberRequirementRefusal(new(gameId, context.NexusModId), HasCurrentModAdultBadge
                ? NexusAdultContentAccess.AdultRestricted
                : NexusAdultContentAccess.ClassificationUnavailableRestricted);
        UpdateCurrentModMetadataPresentation();
    }

    private void MaskShortlistMetadata(string gameDomain, long modId)
    {
        var item = ShortlistItems.FirstOrDefault(i => i.NexusModId == modId &&
            string.Equals(i.GameDomain, gameDomain, StringComparison.OrdinalIgnoreCase));
        if (item is not null || !_shortlistLoaded)
            _maskedShortlistMetadata.Add(ShortlistIdentity(gameDomain, modId));
        item?.HideRestrictedMetadata();
    }

    private void UpdateCurrentModMetadataPresentation()
    {
        if (_isDisposed) return;
        NotifyCurrentModDownloaderStateChanged();
        var context = _currentPageContext;
        var cached = context is not null && _nexusApi is null ? ShortlistItems.FirstOrDefault(i =>
            i.NexusModId == context.NexusModId &&
            string.Equals(i.GameDomain, context.GameDomain, StringComparison.OrdinalIgnoreCase)) : null;
        var metadata = _protectedDisplay.Root is { } scoped && scoped.IsCurrent() ? scoped.Metadata :
            !_ordinaryAccess.IsCancellationRequested ? _currentMetadata : null;
        var name = metadata?.Name ?? cached?.Name;
        CurrentModTitle = context is null ? "" : string.IsNullOrWhiteSpace(name) ? $"Nexus Mod #{context.NexusModId}" : name;
        CurrentModSubtitle = context is null ? "" : $"# {context.NexusModId}";
        CurrentModAuthor = Format("NexusBrowserPanelAuthor", metadata?.Author ?? cached?.Author);
        CurrentModVersion = Format("NexusBrowserPanelVersion", metadata?.Version ?? cached?.LastKnownVersion);
        CurrentModCategory = Format("NexusBrowserPanelCategory", metadata?.Category);
    }

    private void PublishProtectedRoot(NexusPageContext context, NexusModDisplaySnapshot response)
    {
        _protectedDisplay.ShowRoot(response);
        _metadataRestriction = null;
        _knownAdultFailure = true;
        // Protected labels are never copied to ordinary cached metadata or a durable bookmark.
        MaskShortlistMetadata(context.GameDomain, context.NexusModId);
        ShortlistItems.FirstOrDefault(item => item.NexusModId == context.NexusModId &&
            string.Equals(item.GameDomain, context.GameDomain, StringComparison.OrdinalIgnoreCase))?.PresentProtectedMetadata(response);
        _metadataFailureKey = response.HasVerifiedFiles ? null : "NexusReadAdultFilesChecking";
        MetadataErrorText = _metadataFailureKey is null ? null : _localization.Get(_metadataFailureKey);
        UpdateCurrentModMetadataPresentation();
    }

    private void OnProtectedRevoked()
    {
        var hadRoot = _protectedDisplay.Root is not null;
        _protectedDisplay.Clear(ForwardRequirements);
        ClearProtectedRequirements();
        if (hadRoot && _currentPageContext is { } context)
        {
            ApplyMetadataFailure(context, new NexusApiReadException(NexusApiReadFailure.Restricted, isKnownAdult: true));
        }
    }

    private string? Format(string key, string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : string.Format(_localization.Get(key), value);

    public async Task RefreshRequirementsAsync()
    {
        if (_currentPageContext is not { } context || _requirementRefreshService is null)
            return;
        RevalidateCurrentMetadata();
        var navigation = _pageCancellation.Token;
        var contextGen = Volatile.Read(ref _currentContextGeneration);
        var reqGen = Interlocked.Increment(ref _requirementsQueryGeneration);
        await FetchModRequirementsAsync(context, contextGen, reqGen, navigation, showCached: false);
    }

    private async Task FetchModRequirementsAsync(NexusPageContext context, long contextGen, long reqGen,
        CancellationToken navigation, bool showCached = true)
    {
        bool Current() => !_isDisposed && !navigation.IsCancellationRequested && contextGen == Volatile.Read(ref _currentContextGeneration) &&
            reqGen == Volatile.Read(ref _requirementsQueryGeneration);
        if (_requirementRelationsService is null || !Current() ||
            !NexusGameIdentityBridge.TryGetNexusGameId(context.GameDomain, out var gameId)) return;
        var identity = new NexusModIdentity(gameId, context.NexusModId);
        var entered = false;
        try
        {
            IsRequirementsLoading = true; RequirementsErrorText = null;
            if (showCached)
            {
                var cached = await _requirementRelationsService.LoadRelationsAsync(identity, navigation);
                if (!Current()) return;
                ApplyRequirements(cached);
            }
            if (_requirementRefreshService is not null)
            {
                await _requirementsGate.WaitAsync(navigation);
                entered = true;
                if (!Current()) return;
                var syncResult = await _requirementRefreshService.RefreshAsync(identity, navigation);
                if (!Current()) return;
                var relations = await _requirementRelationsService.LoadRelationsAsync(identity, navigation);
                if (!Current()) return;
                ApplyRequirements(relations, syncResult.Forward);
                if (syncResult.Forward.Outcome == NexusRequirementTraversalOutcome.Failed)
                    ReportRequirementsFailure();
                _requirementsGate.Release();
                entered = false;
            }
            if (_nexusApi is NexusApiClient api && Current())
                await _protectedDisplay.RefreshRequirementsAsync(api, ForwardRequirements.ToArray(), navigation, Current);
        }
        catch { if (Current()) ReportRequirementsFailure(); }
        finally
        {
            if (Current()) IsRequirementsLoading = false;
            if (entered) _requirementsGate.Release();
        }
    }

    private void ApplyRequirements(NexusRequirementRelations relations, NexusRequirementTraversalSyncResult? refresh = null)
    {
        if (_isDisposed) return;

        ClearRequirementRows();
        _protectedDisplay.ClearRequirements(ForwardRequirements);
        var protectedAccess = refresh?.ProtectedAccess ?? default;
        var allowed = !protectedAccess.IsCancellationRequested;
        var account = allowed && refresh?.AccountForward is not null && !refresh.AccountSession.IsCancellationRequested
            ? refresh.AccountForward : null;
        _protectedRequirementsFallback = account is not null && protectedAccess.CanBeCanceled ? relations : null;
        if (_protectedRequirementsFallback is not null)
            _protectedDisplay.WatchRequirementSource(protectedAccess, ClearProtectedRequirements);
        _hasAccountRequirements = account is not null;
        _hasCompleteRequirements = account is null && relations.Forward.State?.HasSuccessfulSnapshot == true;
        foreach (var edge in (account ?? relations.Forward).Relations)
        {
            var projected = edge;
            if (NexusGameIdentityBridge.GetEffectiveTargetIdentity(edge.Edge.Target) is { } target)
            {
                if (_refusedRequirements.TryGetValue(target, out var refusal))
                    projected = edge with { ContentAccess = refusal };
                if (projected.ContentAccess == NexusAdultContentAccess.AdultRestricted &&
                    NexusGameIdentityBridge.TryGetGameDomain(target.GameId, out var domain))
                    MaskShortlistMetadata(domain, target.ModId);
            }
            ForwardRequirements.Add(new NexusBrowserRequirementItemViewModel(projected, _localization, _requestNavigate,
                _requirementRelationsService, _requestNavigateDownloads, ShowOperationFailure,
                account is null ? default : refresh!.AccountSession, RememberRequirementRefusal));
        }

        _hasScopedRequirementOutcome = refresh?.IsAccountScoped == true;
        _publicRequirementsAmbiguous = relations.IsForwardSourceAmbiguous;
        _isRequirementsAmbiguous = _hasScopedRequirementOutcome ? refresh!.IsSourceAmbiguous :
            refresh?.IsSourceAmbiguous == true || _publicRequirementsAmbiguous;
        OnPropertyChanged(nameof(ForwardRequirementsHeader)); OnPropertyChanged(nameof(ReverseRequirementsHeader));
        OnPropertyChanged(nameof(HasForwardRequirements)); OnPropertyChanged(nameof(HasReverseRequirements)); OnPropertyChanged(nameof(HasAnyRequirements));
        OnPropertyChanged(nameof(IsRequirementsAmbiguous)); OnPropertyChanged(nameof(AmbiguousRequirementsMessage)); OnPropertyChanged(nameof(NoRequirementsMessage));
        OnPropertyChanged(nameof(HasConfirmedNoRequirements));
    }

    private void ClearProtectedRequirements()
    {
        if (_protectedRequirementsFallback is not { } fallback)
            return;
        _protectedRequirementsFallback = null;
        ApplyRequirements(fallback);
    }

    private void ReportRequirementsFailure() => RequirementsErrorText = _localization.Get(
        _hasCompleteRequirements ? "NexusRequirementsStale" : "NexusBrowserPanelRequirementsError");

    private void RememberRequirementRefusal(NexusModIdentity identity, NexusAdultContentAccess access)
    {
        if (_refusedRequirements.TryGetValue(identity, out var previous) && previous == NexusAdultContentAccess.AdultRestricted)
            access = previous;
        _refusedRequirements[identity] = access;
        foreach (var row in ForwardRequirements)
        {
            if (NexusGameIdentityBridge.GetEffectiveTargetIdentity(row.Edge.Target) == identity)
                row.MaskRestrictedContent(access);
        }
        if (NexusGameIdentityBridge.TryGetGameDomain(identity.GameId, out var domain))
            MaskShortlistMetadata(domain, identity.ModId);
    }

    private void ClearRequirementRows()
    {
        foreach (var row in ForwardRequirements.Concat(ReverseRequirements))
            row.Invalidate();
        ForwardRequirements.Clear();
        ReverseRequirements.Clear();
    }

    private async Task RefreshCurrentModLocalStateAsync(NexusPageContext context, long localStateGen,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var state = await _localStateService.QueryAsync(context.GameDomain, context.NexusModId, cancellationToken);
            if (localStateGen != Volatile.Read(ref _localStateQueryGeneration) || _isDisposed) return;
            ApplyCurrentModLocalState(state);
        }
        catch { if (localStateGen == Volatile.Read(ref _localStateQueryGeneration) && !_isDisposed) ClearLocalState(); }
    }

    private void ApplyCurrentModLocalState(NexusModLocalState state)
    {
        if (_isDisposed) return;
        IsCurrentModShortlisted = state.IsShortlisted; IsInDownloader = state.IsInDownloader;
        IsDownloaded = state.IsDownloaded; IsInLibrary = state.IsInLibrary;
        IsInstalled = state.IsInstalled; InstalledVersion = state.InstalledVersion;

        LocalVersionsText = state.LocalVersions.Count > 0 ? string.Format(_localization.Get("NexusBrowserPanelLocalVersions"), string.Join(", ", state.LocalVersions)) : null;

        if (state.IsInstalled)
            LocalStatusText = !string.IsNullOrWhiteSpace(state.InstalledVersion) ? string.Format(_localization.Get("NexusBrowserPanelInstalledVersion"), state.InstalledVersion) : _localization.Get("NexusBrowserPanelInstalled");
        else if (state.IsDownloaded || state.IsInLibrary) LocalStatusText = _localization.Get("NexusBrowserPanelDownloaded");
        else if (state.IsInDownloader) LocalStatusText = _localization.Get("NexusBrowserPanelAddedToDownloads");
        else LocalStatusText = _localization.Get("NexusBrowserPanelAbsent");

        NotifyCurrentModDownloaderStateChanged();
    }

    private void ClearLocalState()
    {
        if (_isDisposed) return;
        IsInDownloader = false; IsDownloaded = false; IsInLibrary = false;
        IsInstalled = false; InstalledVersion = null; LocalVersionsText = null; LocalStatusText = null;
        NotifyCurrentModDownloaderStateChanged();
    }

    private void ClearMetadataAndRequirements()
    {
        if (_isDisposed) return;
        _currentMetadata = null; CurrentModAuthor = null; CurrentModVersion = null; CurrentModCategory = null;
        _ordinaryWatch.Dispose();
        _ordinaryAccess = default;
        _protectedDisplay.Clear(ForwardRequirements);
        _knownAdultFailure = false;
        _metadataRestriction = null;
        IsMetadataLoading = false; MetadataErrorText = null; _metadataFailureKey = null; IsRequirementsLoading = false; RequirementsErrorText = null; _isRequirementsAmbiguous = false;
        _hasCompleteRequirements = _hasAccountRequirements = false;
        _hasScopedRequirementOutcome = _publicRequirementsAmbiguous = false;
        _protectedRequirementsFallback = null;
        ClearRequirementRows();
        OnPropertyChanged(nameof(ForwardRequirementsHeader)); OnPropertyChanged(nameof(ReverseRequirementsHeader));
        OnPropertyChanged(nameof(HasForwardRequirements)); OnPropertyChanged(nameof(HasReverseRequirements)); OnPropertyChanged(nameof(HasAnyRequirements));
        OnPropertyChanged(nameof(IsRequirementsAmbiguous)); OnPropertyChanged(nameof(AmbiguousRequirementsMessage)); OnPropertyChanged(nameof(NoRequirementsMessage));
        OnPropertyChanged(nameof(HasConfirmedNoRequirements));
    }

    private void ClearCurrentModState()
    {
        if (_isDisposed) return;
        CurrentModTitle = string.Empty; CurrentModSubtitle = string.Empty; IsCurrentModShortlisted = false;
        ClearLocalState(); ClearMetadataAndRequirements();
    }

    public async Task ToggleShortlistAsync()
    {
        if (_currentPageContext is null || !CanToggleShortlist) return;
        ShowOperationFailure(null);
        var generation = Volatile.Read(ref _metadataGeneration);
        var domain = _currentPageContext.GameDomain;
        var modId = _currentPageContext.NexusModId;
        var wasShortlisted = IsCurrentModShortlisted;
        var verifyingProtectedResource = false;

        await _shortlistGate.WaitAsync();
        try
        {
            if (_isDisposed || generation != Volatile.Read(ref _metadataGeneration) || !CanToggleShortlist) return;
            if (wasShortlisted)
            {
                await _shortlistStore.RemoveAsync(domain, modId);
                _maskedShortlistMetadata.Remove(ShortlistIdentity(domain, modId));
                if (_isDisposed) return;
                IsCurrentModShortlisted = false;
            }
            else if (HasCurrentProtectedRoot && _nexusApi is NexusApiClient product)
            {
                var previous = _protectedDisplay.Root!;
                verifyingProtectedResource = true;
                var fresh = await product.GetModDisplayAsync(domain, modId, _sessionCancellation);
                verifyingProtectedResource = false;
                if (!IsCurrentMetadata(generation) || !ReferenceEquals(previous, _protectedDisplay.Root) ||
                    !fresh.IsAdult || !fresh.IsCurrent() ||
                    fresh.SessionCancellation != previous.SessionCancellation)
                    return;
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_sessionCancellation, fresh.SessionCancellation, fresh.Revocation);
                await _shortlistStore.AddAsync(domain, modId, cancellationToken: lifetime.Token);
                MaskShortlistMetadata(domain, modId);
            }
            else
            {
                if (!RootActionsAllowed) return;
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_sessionCancellation,
                    _ordinaryAccess, _pageCancellation.Token);
                await _shortlistStore.AddAsync(domain, modId, name: _currentMetadata?.Name, author: _currentMetadata?.Author,
                    lastKnownVersion: _currentMetadata?.Version, cancellationToken: lifetime.Token);
            }
            if (_isDisposed) return;
            await LoadShortlistAsync();
            if (_isDisposed) return;
            UpdateCurrentModMetadataPresentation();
            var localStateGen = Interlocked.Increment(ref _localStateQueryGeneration);
            await RefreshCurrentModLocalStateAsync(_currentPageContext, localStateGen);
        }
        catch (Exception error)
        {
            if (!IsCurrentMetadata(generation)) return;
            if (_currentPageContext is { } context && error is NexusApiReadException api &&
                NexusFailurePresentation.IsContentRestriction(api))
                ApplyMetadataFailure(context, error);
            ShowOperationFailure(verifyingProtectedResource || error is OperationCanceledException
                ? NexusFailurePresentation.Key(error) : "NexusBrowserPanelOperationError");
        }
        finally { _shortlistGate.Release(); }
    }

    public async Task LoadShortlistAsync()
    {
        if (_isDisposed) return;
        var generation = Interlocked.Increment(ref _shortlistLoadGeneration);
        try
        {
            var entries = await _shortlistStore.LoadEntriesAsync();
            if (_isDisposed || generation != Volatile.Read(ref _shortlistLoadGeneration)) return;

            var ordered = entries.OrderByDescending(e => e.AddedAtUtc).ThenBy(e => e.NexusModId).ToList();
            foreach (var old in ShortlistItems) old.ClearProtectedDisplay();
            ShortlistItems.Clear();
            foreach (var record in ordered)
            {
                var item = new ShortlistEntryItemViewModel(record, _localization, OnOpenItemInNexus, RemoveItemAsync)
                {
                    HasCurrentResourceAccess = () => HasCurrentProtectedRoot &&
                        _protectedDisplay.Root!.Metadata.ModId == record.NexusModId &&
                        string.Equals(_protectedDisplay.Root.Metadata.GameDomain, record.GameDomain, StringComparison.OrdinalIgnoreCase)
                };
                var identity = ShortlistIdentity(record.GameDomain, record.NexusModId);
                if (HasContentRestriction && _currentPageContext is { } context && record.NexusModId == context.NexusModId &&
                    string.Equals(record.GameDomain, context.GameDomain, StringComparison.OrdinalIgnoreCase))
                    _maskedShortlistMetadata.Add(identity);
                if (_maskedShortlistMetadata.Contains(identity))
                    item.HideRestrictedMetadata();
                if (_nexusApi is NexusApiClient product &&
                    product.TryGetCachedAdultDisplay(item.GameDomain, item.NexusModId, out var cached) && cached is not null)
                    item.PresentProtectedMetadata(cached);
                ShortlistItems.Add(item);
            }
            if (IsShortlistTabSelected) ActivateShortlistDisplay();
            _shortlistLoaded = true;

            OnPropertyChanged(nameof(ShortlistTabHeader));
            OnPropertyChanged(nameof(IsShortlistEmpty));

            if (_currentPageContext is not null)
            {
                var currentMatching = ShortlistItems.FirstOrDefault(i =>
                    i.NexusModId == _currentPageContext.NexusModId &&
                    string.Equals(i.GameDomain, _currentPageContext.GameDomain, StringComparison.OrdinalIgnoreCase));

                IsCurrentModShortlisted = currentMatching is not null;
                UpdateCurrentModMetadataPresentation();
            }

            if (_isDisposed || generation != Volatile.Read(ref _shortlistLoadGeneration)) return;
            await RefreshLocalRowsAsync(context: null, [], ShortlistItems.ToArray(),
                () => !_isDisposed && generation == Volatile.Read(ref _shortlistLoadGeneration), _pageCancellation.Token);
        }
        catch { }
    }

    private static (string Game, long Mod) ShortlistIdentity(string gameDomain, long modId) =>
        (gameDomain.ToLowerInvariant(), modId);

    private void OnOpenItemInNexus(ShortlistEntryItemViewModel item)
    {
        if (_isDisposed || item is null || !item.CanOpenInNexus) return;
        _requestNavigate($"https://www.nexusmods.com/{item.GameDomain}/mods/{item.NexusModId}");
    }

    private void ActivateShortlistDisplay()
    {
        if (_isDisposed || _nexusApi is not NexusApiClient product || _shortlistDisplayRead?.IsCompleted == false)
            return;
        StopShortlistDisplayRead();
        _shortlistDisplayCancellation = CancellationTokenSource.CreateLinkedTokenSource(_sessionCancellation);
        _shortlistDisplayRead = ReadShortlistDisplayAsync(product, _shortlistDisplayCancellation.Token);
    }

    private async Task ReadShortlistDisplayAsync(NexusApiClient product, CancellationToken ct)
    {
        var candidates = ShortlistItems.Where(item => item.NeedsProtectedLookup).ToArray();
        foreach (var group in candidates.Chunk(4))
        {
            if (ct.IsCancellationRequested)
                return;
            await Task.WhenAll(group.Select(ReadOneAsync));
        }

        async Task ReadOneAsync(ShortlistEntryItemViewModel item)
        {
            try
            {
                var response = await product.GetModDisplayAsync(item.GameDomain, item.NexusModId, ct);
                if (!ct.IsCancellationRequested && ShortlistItems.Contains(item))
                    item.PresentProtectedMetadata(response);
            }
            catch (Exception failure) when (failure is NexusApiReadException or NexusAuthenticatedFeatureUnavailableException
                or OperationCanceledException) { /* Bookmarks can remain neutral. */ }
        }
    }

    private void StopShortlistDisplayRead()
    {
        _shortlistDisplayCancellation?.Cancel();
        _shortlistDisplayCancellation?.Dispose();
        _shortlistDisplayCancellation = null;
        _shortlistDisplayRead = null;
    }

    public async Task RemoveItemAsync(ShortlistEntryItemViewModel item)
    {
        if (_isDisposed || item is null) return;
        ShortlistOperationErrorText = null;
        await _shortlistGate.WaitAsync();
        try
        {
            if (_isDisposed) return;
            await _shortlistStore.RemoveAsync(item.GameDomain, item.NexusModId);
            _maskedShortlistMetadata.Remove(ShortlistIdentity(item.GameDomain, item.NexusModId));
            if (_isDisposed) return;
            ShortlistItems.Remove(item);
            item.ClearProtectedDisplay();
            OnPropertyChanged(nameof(ShortlistTabHeader)); OnPropertyChanged(nameof(IsShortlistEmpty));

            if (_currentPageContext is not null && _currentPageContext.NexusModId == item.NexusModId && string.Equals(_currentPageContext.GameDomain, item.GameDomain, StringComparison.OrdinalIgnoreCase))
            {
                IsCurrentModShortlisted = false;
                UpdateCurrentModMetadataPresentation();
                var localStateGen = Interlocked.Increment(ref _localStateQueryGeneration);
                await RefreshCurrentModLocalStateAsync(_currentPageContext, localStateGen);
            }
        }
        catch { if (!_isDisposed) ShortlistOperationErrorText = _localization.Get("NexusBrowserPanelOperationError"); }
        finally { _shortlistGate.Release(); }
    }

    private void Localization_OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_isDisposed) return;
        OnPropertyChanged(nameof(CurrentModTabHeader)); OnPropertyChanged(nameof(ShortlistTabHeader));
        OnPropertyChanged(nameof(LocalStatusHeader)); OnPropertyChanged(nameof(NoModMessage));
        OnPropertyChanged(nameof(EmptyShortlistMessage)); OnPropertyChanged(nameof(ShortlistButtonText));
        OnPropertyChanged(nameof(ForwardRequirementsHeader)); OnPropertyChanged(nameof(ReverseRequirementsHeader));
        OnPropertyChanged(nameof(NoRequirementsMessage)); OnPropertyChanged(nameof(CurrentModAdultBadgeText));

        if (_operationFailureKey is { } operationKey) ShowOperationFailure(operationKey);
        if (_metadataFailureKey is { } metadataKey) MetadataErrorText = _localization.Get(metadataKey);
        if (!string.IsNullOrEmpty(RequirementsErrorText))
            RequirementsErrorText = _localization.Get(_hasCompleteRequirements ? "NexusRequirementsStale" : "NexusBrowserPanelRequirementsError");

        UpdateCurrentModMetadataPresentation();
        NotifyCurrentModDownloaderStateChanged();

        var context = _currentPageContext;
        if (_localRead?.IsCompleted != false)
            _localRead = RefreshLocalRowsAsync(context, [], ShortlistItems.ToArray(),
                () => !_isDisposed && ReferenceEquals(context, _currentPageContext), _pageCancellation.Token);
        foreach (var item in ShortlistItems)
            item.RefreshLocalization();
        foreach (var item in ForwardRequirements) item.RefreshLocalization();
        foreach (var item in ReverseRequirements) item.RefreshLocalization();
    }

    public async Task AddCurrentModToDownloadsAsync()
    {
        if (!_isDisposed && HasActiveModContext && HasContentRestriction && !RootFileActionsAllowed)
        {
            ShowOperationFailure(_metadataFailureKey);
            return;
        }
        if (_currentPageContext is null || !CanAddToCurrentModDownloads || _requirementRelationsService is null || _isDisposed) return;
        var context = _currentPageContext;
        var generation = Volatile.Read(ref _metadataGeneration);
        if (!NexusGameIdentityBridge.TryGetNexusGameId(context.GameDomain, out var gameId)) return;

        var identity = new NexusModIdentity(gameId, context.NexusModId);
        var name = HasContentRestriction ? $"Nexus Mod #{context.NexusModId}" :
            !string.IsNullOrWhiteSpace(_currentMetadata?.Name) ? _currentMetadata.Name : CurrentModTitle;
        var safeUrl = $"https://www.nexusmods.com/{context.GameDomain}/mods/{context.NexusModId}";

        try
        {
            ShowOperationFailure(null);
            var added = await _requirementRelationsService.AddToDownloadsAsync(identity, name, safeUrl, _sessionCancellation);
            if (!IsCurrentMetadata(generation)) return;
            if (added)
            {
                var localStateGen = Interlocked.Increment(ref _localStateQueryGeneration);
                await RefreshCurrentModLocalStateAsync(context, localStateGen);
                NotifyCurrentModDownloaderStateChanged();
            }
            else ShowOperationFailure("RelationAddToDownloadsFailed");
        }
        catch (Exception error)
        {
            if (!IsCurrentMetadata(generation))
                return;
            if (error is NexusApiReadException api && NexusFailurePresentation.IsContentRestriction(api))
                ApplyMetadataFailure(context, error);
            ShowOperationFailure(NexusFailurePresentation.Key(error));
        }
    }

    public void OpenCurrentModInDownloads()
    {
        if (_currentPageContext is null || !CanOpenCurrentModInDownloads || _isDisposed) return;
        var context = _currentPageContext;
        if (!NexusGameIdentityBridge.TryGetNexusGameId(context.GameDomain, out var gameId)) return;
        var identity = new NexusModIdentity(gameId, context.NexusModId);
        _requestNavigateDownloads?.Invoke(identity);
    }

    public async Task OnActivatedAsync(CancellationToken cancellationToken = default)
    {
        if (_isDisposed || cancellationToken.IsCancellationRequested || _localRead?.IsCompleted == false)
            return;
        var context = _currentPageContext;
        var contextGeneration = Volatile.Read(ref _currentContextGeneration);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _pageCancellation.Token);
        _localRead = RefreshLocalRowsAsync(context, ForwardRequirements.ToArray(), ShortlistItems.ToArray(),
            () => !_isDisposed && contextGeneration == Volatile.Read(ref _currentContextGeneration), lifetime.Token);
        await _localRead;
    }

    private async Task RefreshLocalRowsAsync(NexusPageContext? context, NexusBrowserRequirementItemViewModel[] requirements,
        ShortlistEntryItemViewModel[] shortlist, Func<bool> isCurrent, CancellationToken ct)
    {
        var targets = new Dictionary<(string Game, long Mod), List<Action<NexusModLocalState>>>();
        if (context is not null)
        {
            var rootGeneration = Interlocked.Increment(ref _localStateQueryGeneration);
            Add(context.GameDomain, context.NexusModId, state =>
            {
                if (rootGeneration == Volatile.Read(ref _localStateQueryGeneration))
                    ApplyCurrentModLocalState(state);
            });
        }
        foreach (var row in requirements)
            if (row.NexusModId is { } id && row.GameId is { } game && NexusGameIdentityBridge.TryGetGameDomain(game, out var domain))
                Add(domain, id, result => { if (ForwardRequirements.Contains(row)) row.UpdateLocalState(result); });
        foreach (var item in shortlist)
            Add(item.GameDomain, item.NexusModId, result => { if (ShortlistItems.Contains(item)) item.UpdateLocalState(result, _localization); });

        try
        {
            IReadOnlyList<NexusModLocalState> states;
            if (_localStateService is NexusModLocalStateService product)
                states = await product.QueryBatchAsync(targets.Keys.ToArray(), ct);
            else
            {
                var values = new List<NexusModLocalState>();
                foreach (var (game, mod) in targets.Keys)
                    values.Add(await _localStateService.QueryAsync(game, mod, ct));
                states = values;
            }
            if (!isCurrent() || ct.IsCancellationRequested)
                return;
            foreach (var state in states)
                if (targets.TryGetValue(ShortlistIdentity(state.GameDomain, state.NexusModId), out var consumers))
                    foreach (var consume in consumers) consume(state);
        }
        catch (Exception) { /* A local read failure leaves the existing status unchanged. */ }

        void Add(string game, long mod, Action<NexusModLocalState> consume)
        {
            var key = ShortlistIdentity(game, mod);
            if (!targets.TryGetValue(key, out var list))
                targets.Add(key, list = []);
            list.Add(consume);
        }
    }

    private void NotifyCurrentModDownloaderStateChanged()
    {
        OnPropertyChanged(nameof(HasContentRestriction));
        OnPropertyChanged(nameof(HasCurrentModAdultBadge));
        OnPropertyChanged(nameof(ShowAddCurrentModToDownloads));
        OnPropertyChanged(nameof(CurrentModDownloadRestriction));
        OnPropertyChanged(nameof(InstalledVersion));
        OnPropertyChanged(nameof(LocalVersionsText));
        OnPropertyChanged(nameof(LocalStatusText));
        OnPropertyChanged(nameof(CanAddToCurrentModDownloads));
        OnPropertyChanged(nameof(CanOpenCurrentModInDownloads));
        OnPropertyChanged(nameof(HasCurrentModDownloaderAction));
        OnPropertyChanged(nameof(CurrentModDownloaderActionText));
        (AddCurrentModToDownloadsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (OpenCurrentModInDownloadsCommand as RelayCommand)?.NotifyCanExecuteChanged();
        (ToggleShortlistCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        var metadata = HasCurrentProtectedRoot ? _protectedDisplay.Root!.Metadata : null;
        (string Domain, long ModId)? current = metadata is null ? null : ShortlistIdentity(metadata.GameDomain, metadata.ModId);
        if (current != _shortlistAuthorizedResource)
        {
            var previous = _shortlistAuthorizedResource;
            _shortlistAuthorizedResource = current;
            foreach (var item in ShortlistItems)
            {
                var identity = ShortlistIdentity(item.GameDomain, item.NexusModId);
                if (identity == previous || identity == current)
                    item.NotifyResourceAccessChanged();
            }
        }
    }

    internal void ReportBrowserDownloadBlocked() => ShowOperationFailure("BrowserManualDownloadUnsupported");

    private void ShowOperationFailure(string? key)
    {
        if (_isDisposed) return;
        _operationFailureKey = key;
        ShortlistOperationErrorText = key is null ? null : _localization.Get(key);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _pageCancellation.Cancel();
        _pageCancellation.Dispose();
        _ordinaryWatch.Dispose();
        StopShortlistDisplayRead();
        foreach (var item in ShortlistItems) item.ClearProtectedDisplay();
        _protectedDisplay.Clear(ForwardRequirements);
        _protectedDisplay.Dispose();
        _localization.LanguageChanged -= Localization_OnLanguageChanged;
        ClearRequirementRows();
    }
}

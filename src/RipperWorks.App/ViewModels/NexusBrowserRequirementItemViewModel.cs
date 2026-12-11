using System.Windows.Input;
using RipperWorks.App.Services;
using RipperWorks.Core;
using RipperWorks.Downloader;

namespace RipperWorks.App.ViewModels;

public sealed class NexusBrowserRequirementItemViewModel : ObservableObject
{
    private readonly Action<string> _requestNavigate;
    private readonly LocalizationService _localization;
    private readonly INexusRequirementRelationsService? _relationsService;
    private readonly Action<NexusModIdentity>? _requestNavigateDownloads;
    private readonly Action<string?>? _reportFailure;
    private readonly Action<NexusModIdentity, NexusAdultContentAccess>? _rememberRefusal;
    private readonly CancellationToken _accountSession;
    private bool _isAddedToDownloads;
    private bool _invalidated;
    private NexusModDisplaySnapshot? _protectedDisplay;

    public NexusBrowserRequirementItemViewModel(
        NexusRequirementProjectedEdge projectedEdge,
        LocalizationService localization,
        Action<string> requestNavigate,
        INexusRequirementRelationsService? relationsService = null,
        Action<NexusModIdentity>? requestNavigateDownloads = null)
        : this(projectedEdge, localization, requestNavigate, relationsService, requestNavigateDownloads, null, default)
    {
    }

    internal NexusBrowserRequirementItemViewModel(
        NexusRequirementProjectedEdge projectedEdge, LocalizationService localization, Action<string> requestNavigate,
        INexusRequirementRelationsService? relationsService, Action<NexusModIdentity>? requestNavigateDownloads,
        Action<string?>? reportFailure, CancellationToken accountSession,
        Action<NexusModIdentity, NexusAdultContentAccess>? rememberRefusal = null)
    {
        Edge = projectedEdge.Edge;
        LocalState = projectedEdge.LocalState;
        ContentAccess = projectedEdge.ContentAccess;
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _requestNavigate = requestNavigate ?? throw new ArgumentNullException(nameof(requestNavigate));
        _relationsService = relationsService;
        _requestNavigateDownloads = requestNavigateDownloads;
        _reportFailure = reportFailure;
        _rememberRefusal = rememberRefusal;
        _accountSession = accountSession;

        if (IsContentRestricted)
        {
            IsExternal = Edge.Target is NexusExternalRequirementTarget;
            DisplayName = RestrictedTitle();
            Notes = RestrictedDescription();
        }
        else if (Edge.ObservedThrough == NexusRequirementTraversal.ForwardRequirements)
        {
            if (Edge.Target is NexusModRequirementTarget modTarget)
            {
                NexusModId = modTarget.Identity.ModId;
                GameId = modTarget.Identity.GameId;
                DisplayName = !string.IsNullOrWhiteSpace(modTarget.DisplayName)
                    ? modTarget.DisplayName
                    : string.Format(_localization.Get("NexusModFallback"), modTarget.Identity.ModId);
                Notes = Edge.Notes;
                IsExternal = false;
            }
            else if (Edge.Target is NexusExternalRequirementTarget extTarget)
            {
                NexusModId = null;
                GameId = null;
                DisplayName = !string.IsNullOrWhiteSpace(extTarget.DisplayName)
                    ? extTarget.DisplayName
                    : _localization.Get("NexusExternalRequirement");
                Notes = Edge.Notes;
                IsExternal = true;
            }
            else
            {
                DisplayName = _localization.Get("NexusExternalRequirement");
                IsExternal = true;
            }
        }
        else
        {
            // Reverse required-by: the source mod is the one requiring this mod
            NexusModId = Edge.Source.ModId;
            GameId = Edge.Source.GameId;
            DisplayName = !string.IsNullOrWhiteSpace(Edge.SourceMetadata?.DisplayName)
                ? Edge.SourceMetadata.DisplayName
                : string.Format(_localization.Get("NexusModFallback"), Edge.Source.ModId);
            Notes = Edge.Notes;
            IsExternal = false;
        }

        OpenInNexusCommand = new RelayCommand(OpenInNexus, () => CanOpenInNexus);
        AddToDownloadsCommand = new AsyncRelayCommand(AddToDownloadsAsync, () => CanAddToDownloads);
        OpenInDownloadsCommand = new RelayCommand(OpenInDownloads, () => CanOpenInDownloads);
    }

    public NexusModRequirementEdge Edge { get; }
    public NexusRequirementLocalState LocalState { get; private set; }
    public NexusAdultContentAccess ContentAccess { get; private set; }
    public long? NexusModId { get; private set; }
    public long? GameId { get; private set; }
    public string DisplayName { get; private set; }
    public string? Notes { get; private set; }
    public bool IsExternal { get; }
    public bool IsContentRestricted => ContentAccess.IsRestricted();
    public bool HasAdultIndicator =>
        ContentAccess is NexusAdultContentAccess.AdultAllowed or NexusAdultContentAccess.AdultRestricted;
    public string AdultIndicatorText => _localization.Get(IsContentRestricted ? "NexusAdultAgeBadge" : "NexusAdultBadge");

    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);
    private bool HasCurrentProtectedDisplay => _protectedDisplay?.IsCurrent() == true;
    // The command may open the verified picker; the Downloads boundary independently admits the file.
    private bool FileActionsAllowed => !IsContentRestricted || HasCurrentProtectedDisplay;
    private NexusModIdentity? ActionIdentity => NexusModId is { } mod && GameId is { } game ? new(game, mod) :
        FileActionsAllowed && HasCurrentProtectedDisplay ? NexusGameIdentityBridge.GetEffectiveTargetIdentity(Edge.Target) : null;

    public bool CanOpenInNexus =>
        !_invalidated && !_accountSession.IsCancellationRequested &&
        ActionIdentity is { ModId: > 0, GameId: NexusGameIdentityBridge.Cyberpunk2077NexusGameId };

    public bool IsInDownloader =>
        _isAddedToDownloads || LocalState.Availability == NexusRequirementLocalAvailability.InDownloads;

    public bool CanAddToDownloads =>
        !_invalidated && !_accountSession.IsCancellationRequested && FileActionsAllowed &&
        !IsExternal &&
        ActionIdentity is not null &&
        !IsInDownloader &&
        LocalState.Availability == NexusRequirementLocalAvailability.Missing;

    public bool CanOpenInDownloads =>
        !_invalidated && !_accountSession.IsCancellationRequested && FileActionsAllowed &&
        !IsExternal &&
        ActionIdentity is not null &&
        IsInDownloader;

    public bool HasDownloaderAction => CanAddToDownloads || CanOpenInDownloads;
    public bool ShowAddToDownloads => CanAddToDownloads || !FileActionsAllowed && !IsExternal;

    public string DownloaderActionText => CanOpenInDownloads
        ? _localization.Get("NexusBrowserPanelOpenInDownloads")
        : _localization.Get("NexusBrowserPanelAddToDownloads");

    public string LocalStatusText => !FileActionsAllowed
        ? _localization.Get("NexusContentRestrictedStatus")
        : IsInDownloader
        ? _localization.Get("NexusBrowserPanelAddedToDownloads")
        : (LocalState.Availability switch
        {
            NexusRequirementLocalAvailability.Installed => _localization.Get("InstallationInstalled"),
            NexusRequirementLocalAvailability.InLibrary => _localization.Get("NexusRelationStateInLibrary"),
            NexusRequirementLocalAvailability.InDownloads => _localization.Get("NexusBrowserPanelAddedToDownloads"),
            NexusRequirementLocalAvailability.Missing => _localization.Get("NexusRelationStateMissing"),
            NexusRequirementLocalAvailability.External => _localization.Get("NexusRelationStateExternal"),
            _ => _localization.Get("NexusRelationStateMissing")
        });

    public string OpenOnNexusText => _localization.Get("NexusBrowserPanelOpenOnNexus");

    public ICommand OpenInNexusCommand { get; }
    public ICommand AddToDownloadsCommand { get; }
    public ICommand OpenInDownloadsCommand { get; }

    public async Task AddToDownloadsAsync()
    {
        if (!CanAddToDownloads || ActionIdentity is not { } identity || _relationsService is null)
            return;

        var safeUrl = NexusGameIdentityBridge.TryGetGameDomain(identity.GameId, out var domain)
            ? $"https://www.nexusmods.com/{domain}/mods/{identity.ModId}"
            : null;

        try
        {
            _reportFailure?.Invoke(null);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_accountSession,
                _protectedDisplay?.SessionCancellation ?? default, _protectedDisplay?.Revocation ?? default);
            var name = IsContentRestricted ? $"Nexus Mod #{identity.ModId}" : DisplayName;
            var added = await _relationsService.AddToDownloadsAsync(identity, name, safeUrl, lifetime.Token);
            if (_invalidated || _accountSession.IsCancellationRequested) return;
            if (added)
            {
                _isAddedToDownloads = true;
                NotifyDownloaderStateChanged();
            }
            else _reportFailure?.Invoke("RelationAddToDownloadsFailed");
        }
        catch (Exception error)
        {
            if (_invalidated || _accountSession.IsCancellationRequested)
                return;
            if (error is NexusApiReadException api && NexusFailurePresentation.IsContentRestriction(api))
            {
                MaskRestrictedContent(api.IsKnownAdult || NexusFailurePresentation.IsKnownAdult(api.Reason)
                    ? NexusAdultContentAccess.AdultRestricted
                    : NexusAdultContentAccess.ClassificationUnavailableRestricted);
                _rememberRefusal?.Invoke(identity, ContentAccess);
            }
            _reportFailure?.Invoke(NexusFailurePresentation.Key(error));
        }
    }

    internal void MaskRestrictedContent(NexusAdultContentAccess access)
    {
        ClearProtectedMetadata();
        if (!access.IsRestricted() || ContentAccess == access ||
            ContentAccess == NexusAdultContentAccess.AdultRestricted)
            return;
        ContentAccess = access;
        NexusModId = GameId = null;
        OnPropertyChanged(nameof(ContentAccess));
        OnPropertyChanged(nameof(NexusModId));
        OnPropertyChanged(nameof(GameId));
        OnPropertyChanged(nameof(IsContentRestricted));
        OnPropertyChanged(nameof(HasAdultIndicator));
        RefreshLocalization();
        NotifyDownloaderStateChanged();
    }

    internal void Invalidate()
    {
        _invalidated = true;
        ClearProtectedMetadata();
        NotifyDownloaderStateChanged();
        ((RelayCommand)OpenInNexusCommand).NotifyCanExecuteChanged();
    }

    public void OpenInDownloads()
    {
        if (!CanOpenInDownloads || ActionIdentity is not { } identity)
            return;
        _requestNavigateDownloads?.Invoke(identity);
    }

    public void UpdateLocalState(NexusModLocalState state)
    {
        if (IsExternal) return;
        _isAddedToDownloads = false;
        var availability = state.IsInstalled
            ? NexusRequirementLocalAvailability.Installed
            : (state.IsInLibrary || state.IsDownloaded)
                ? NexusRequirementLocalAvailability.InLibrary
                : state.IsInDownloader
                    ? NexusRequirementLocalAvailability.InDownloads
                    : NexusRequirementLocalAvailability.Missing;

        LocalState = LocalState with { Availability = availability };
        NotifyDownloaderStateChanged();
    }

    private void NotifyDownloaderStateChanged()
    {
        OnPropertyChanged(nameof(IsInDownloader));
        OnPropertyChanged(nameof(CanOpenInNexus));
        OnPropertyChanged(nameof(CanAddToDownloads));
        OnPropertyChanged(nameof(ShowAddToDownloads));
        OnPropertyChanged(nameof(CanOpenInDownloads));
        OnPropertyChanged(nameof(HasDownloaderAction));
        OnPropertyChanged(nameof(DownloaderActionText));
        OnPropertyChanged(nameof(LocalStatusText));
        (AddToDownloadsCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (OpenInDownloadsCommand as RelayCommand)?.NotifyCanExecuteChanged();
        (OpenInNexusCommand as RelayCommand)?.NotifyCanExecuteChanged();
    }

    private void OpenInNexus()
    {
        if (!CanOpenInNexus || ActionIdentity is not { } identity)
            return;

        var url = $"https://www.nexusmods.com/{NexusGameIdentityBridge.Cyberpunk2077GameDomain}/mods/{identity.ModId}";
        _requestNavigate(url);
    }

    public void RefreshLocalization()
    {
        if (IsContentRestricted)
        {
            var shown = _protectedDisplay is { } scoped && scoped.IsCurrent();
            DisplayName = shown ? _protectedDisplay!.Metadata.Name : RestrictedTitle();
            Notes = !shown ? RestrictedDescription() :
                FileActionsAllowed ? null : _localization.Get("NexusReadAdultFilesUnverified");
        }
        else if (Edge.ObservedThrough == NexusRequirementTraversal.ForwardRequirements)
        {
            if (Edge.Target is NexusModRequirementTarget modTarget)
            {
                DisplayName = !string.IsNullOrWhiteSpace(modTarget.DisplayName)
                    ? modTarget.DisplayName
                    : string.Format(_localization.Get("NexusModFallback"), modTarget.Identity.ModId);
            }
            else
            {
                DisplayName = _localization.Get("NexusExternalRequirement");
            }
        }
        else
        {
            DisplayName = !string.IsNullOrWhiteSpace(Edge.SourceMetadata?.DisplayName)
                ? Edge.SourceMetadata.DisplayName
                : string.Format(_localization.Get("NexusModFallback"), Edge.Source.ModId);
        }

        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Notes));
        OnPropertyChanged(nameof(HasNotes));
        OnPropertyChanged(nameof(LocalStatusText));
        OnPropertyChanged(nameof(OpenOnNexusText));
        OnPropertyChanged(nameof(DownloaderActionText));
        OnPropertyChanged(nameof(AdultIndicatorText));
    }

    internal bool TryShowProtectedMetadata(NexusModDisplaySnapshot display)
    {
        var target = NexusGameIdentityBridge.GetEffectiveTargetIdentity(Edge.Target);
        if (_invalidated || _accountSession.IsCancellationRequested ||
            Edge.ObservedThrough != NexusRequirementTraversal.ForwardRequirements ||
            ContentAccess != NexusAdultContentAccess.AdultRestricted ||
            !display.IsAdult || !display.IsCurrent() ||
            target is not { } identity || identity.ModId != display.Metadata.ModId ||
            !NexusGameIdentityBridge.TryGetNexusGameId(display.Metadata.GameDomain, out var gameId) || identity.GameId != gameId)
            return false;
        _protectedDisplay = display;
        RefreshLocalization();
        NotifyDownloaderStateChanged();
        return true;
    }

    internal void ClearProtectedMetadata()
    {
        if (_protectedDisplay is null)
            return;
        _protectedDisplay = null;
        RefreshLocalization();
        NotifyDownloaderStateChanged();
    }

    private string RestrictedTitle() => _localization.Get(
        ContentAccess == NexusAdultContentAccess.AdultRestricted
            ? "NexusAdultRestrictedTitle"
            : "NexusContentUnavailableTitle");

    private string RestrictedDescription() => _localization.Get(
        ContentAccess == NexusAdultContentAccess.AdultRestricted
            ? "NexusAdultRestrictedDescription"
            : "NexusContentUnavailableDescription");
}

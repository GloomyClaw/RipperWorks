using System.Windows.Input;
using RipperWorks.App.Services;
using RipperWorks.Core;
using RipperWorks.Downloader;

namespace RipperWorks.App.ViewModels;

public sealed class ShortlistEntryItemViewModel : ObservableObject
{
    private readonly LocalizationService _localization;
    private bool _isInDownloader;
    private bool _isDownloaded;
    private bool _isInLibrary;
    private bool _isInstalled;
    private string? _installedVersion;
    private string? _localStatusText;
    private bool _metadataRestricted;
    private NexusModDisplaySnapshot? _protectedDisplay;
    private CancellationTokenRegistration _protection;
    internal Func<bool>? HasCurrentResourceAccess { get; set; }

    public ShortlistEntryItemViewModel(
        ShortlistEntryRecord record,
        LocalizationService localization,
        Action<ShortlistEntryItemViewModel> onOpenInNexus,
        Func<ShortlistEntryItemViewModel, Task> onRemoveAsync)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(onOpenInNexus);
        ArgumentNullException.ThrowIfNull(onRemoveAsync);

        _localization = localization;
        GameDomain = record.GameDomain;
        NexusModId = record.NexusModId;
        AddedAtUtc = record.AddedAtUtc;
        Name = record.Name;
        Author = record.Author;
        LastKnownVersion = record.LastKnownVersion;

        DisplayName = !string.IsNullOrWhiteSpace(record.Name)
            ? record.Name
            : $"Nexus Mod #{record.NexusModId}";

        Subtitle = $"# {record.NexusModId}";

        OpenInNexusCommand = new RelayCommand(() => { if (CanOpenInNexus) onOpenInNexus(this); }, () => CanOpenInNexus);
        RemoveCommand = new AsyncRelayCommand(() => onRemoveAsync(this));
    }

    public string GameDomain { get; }
    public long NexusModId { get; }
    public DateTimeOffset AddedAtUtc { get; }
    public string? Name { get; private set; }
    public string? Author { get; private set; }
    public string? LastKnownVersion { get; private set; }
    public string DisplayName { get; private set; }
    public string Subtitle { get; }

    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);
    public bool HasVersion => !string.IsNullOrWhiteSpace(LastKnownVersion);
    internal bool CanOpenInNexus => !_metadataRestricted || _protectedDisplay?.IsCurrent() == true || HasCurrentResourceAccess?.Invoke() == true;
    private NexusModMetadata? Allowed => _protectedDisplay?.IsCurrent() == true ? _protectedDisplay.Metadata : null;
    public string PresentedName => Allowed is { } details ? "18+  " + details.Name : DisplayName;
    public string? PresentedAuthor => Allowed?.Author ?? Author;
    public string? PresentedVersion => Allowed?.Version ?? LastKnownVersion;
    public string? PresentedCategory => Allowed?.Category;
    internal bool NeedsProtectedLookup => _metadataRestricted || string.IsNullOrEmpty(Name);

    internal void PresentProtectedMetadata(NexusModDisplaySnapshot value)
    {
        if (!value.IsAdult || !value.IsCurrent() || value.Metadata.ModId != NexusModId ||
            !string.Equals(value.Metadata.GameDomain, GameDomain, StringComparison.OrdinalIgnoreCase))
            return;
        HideRestrictedMetadata();
        _protection.Dispose();
        _protectedDisplay = value;
        _protection = NexusBrowserProtectedDisplay.Watch(value.Revocation, () =>
        {
            if (ReferenceEquals(_protectedDisplay, value))
                ClearProtectedDisplay();
        });
        NotifyPresentation();
    }

    internal void ClearProtectedDisplay()
    {
        _protection.Dispose();
        _protectedDisplay = null;
        NotifyPresentation();
    }

    private void NotifyPresentation()
    {
        OnPropertyChanged(nameof(PresentedName));
        OnPropertyChanged(nameof(PresentedAuthor));
        OnPropertyChanged(nameof(PresentedVersion));
        OnPropertyChanged(nameof(PresentedCategory));
        NotifyResourceAccessChanged();
    }

    internal void NotifyResourceAccessChanged() => ((RelayCommand)OpenInNexusCommand).NotifyCanExecuteChanged();

    internal void HideRestrictedMetadata()
    {
        if (_metadataRestricted)
            return;
        _metadataRestricted = true;
        Name = Author = LastKnownVersion = null;
        InstalledVersion = null;
        if (IsInstalled)
            LocalStatusText = _localization.Get("NexusBrowserPanelInstalled");
        DisplayName = $"Nexus Mod #{NexusModId}";
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Author));
        OnPropertyChanged(nameof(LastKnownVersion));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(HasAuthor));
        OnPropertyChanged(nameof(HasVersion));
        NotifyPresentation();
        ((RelayCommand)OpenInNexusCommand).NotifyCanExecuteChanged();
    }

    public string OpenOnNexusText => _localization.Get("NexusBrowserPanelOpenOnNexus");
    public string RemoveText => _localization.Get("NexusBrowserPanelRemove");

    public bool IsInDownloader
    {
        get => _isInDownloader;
        private set => SetProperty(ref _isInDownloader, value);
    }

    public bool IsDownloaded
    {
        get => _isDownloaded;
        private set => SetProperty(ref _isDownloaded, value);
    }

    public bool IsInLibrary
    {
        get => _isInLibrary;
        private set => SetProperty(ref _isInLibrary, value);
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        private set => SetProperty(ref _isInstalled, value);
    }

    public string? InstalledVersion
    {
        get => _installedVersion;
        private set => SetProperty(ref _installedVersion, value);
    }

    public string? LocalStatusText
    {
        get => _localStatusText;
        private set => SetProperty(ref _localStatusText, value);
    }

    public ICommand OpenInNexusCommand { get; }
    public ICommand RemoveCommand { get; }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(OpenOnNexusText));
        OnPropertyChanged(nameof(RemoveText));
    }

    public void UpdateLocalState(NexusModLocalState state, LocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(loc);

        IsInDownloader = state.IsInDownloader;
        IsDownloaded = state.IsDownloaded;
        IsInLibrary = state.IsInLibrary;
        IsInstalled = state.IsInstalled;
        InstalledVersion = _metadataRestricted ? null : state.InstalledVersion;

        if (state.IsInstalled)
        {
            LocalStatusText = !_metadataRestricted && !string.IsNullOrWhiteSpace(state.InstalledVersion)
                ? string.Format(loc.Get("NexusBrowserPanelInstalledVersion"), state.InstalledVersion)
                : loc.Get("NexusBrowserPanelInstalled");
        }
        else if (state.IsInLibrary)
        {
            LocalStatusText = loc.Get("NexusBrowserPanelInLibrary");
        }
        else if (state.IsDownloaded)
        {
            LocalStatusText = loc.Get("NexusBrowserPanelDownloaded");
        }
        else if (state.IsInDownloader)
        {
            LocalStatusText = loc.Get("NexusBrowserPanelInDownloads");
        }
        else
        {
            LocalStatusText = null;
        }
    }
}

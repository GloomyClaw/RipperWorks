using System.ComponentModel;
using RipperWorks.Core;
using RipperWorks.Downloader;

namespace RipperWorks.App.ViewModels;

// Bound to a realized row only. Never assign provider display data to DownloaderEntry.
internal sealed class NexusDownloadRowDisplay : ObservableObject, IDisposable
{
    private readonly DownloaderEntry _entry;
    private CancellationTokenSource? _visible;
    private CancellationTokenRegistration _revocation;
    private NexusModDisplaySnapshot? _display;
    private Task? _read;
    private bool _knownAdult;

    internal NexusDownloadRowDisplay(DownloaderEntry entry)
    {
        _entry = entry;
        _entry.PropertyChanged += EntryChanged;
    }

    private NexusModMetadata? Allowed => _display?.IsCurrent() == true && _display.Metadata.ModId == _entry.NexusModId &&
        string.Equals(_display.Metadata.GameDomain, _entry.GameDomain, StringComparison.OrdinalIgnoreCase)
            ? _display.Metadata : null;
    public string Name => _knownAdult ? "18+  " + (Allowed?.Name ?? $"Nexus Mod #{_entry.NexusModId}") : _entry.Name;
    public string Author => Allowed?.Author ?? (_knownAdult ? "" : _entry.Author);
    public string Category => Allowed?.Category ?? (_knownAdult ? "" : _entry.Category);
    public string Version => Allowed?.Version ?? _entry.Version;
    internal bool Owns(DownloaderEntry entry) => ReferenceEquals(_entry, entry);

    internal void Activate(NexusApiClient? api, SemaphoreSlim budget)
    {
        if (_visible is not null || api is null || _entry.Source != DownloaderSource.Nexus ||
            _entry.NexusModId is not > 0 || !string.Equals(_entry.GameDomain, "cyberpunk2077", StringComparison.OrdinalIgnoreCase))
            return;
        _visible = new();
        if (api.TryGetCachedAdultDisplay(_entry.GameDomain, _entry.NexusModId.Value, out var cached) && cached is not null)
            Apply(cached);
        else if (_entry.Name == $"Nexus Mod #{_entry.NexusModId.Value}")
            _read = ReadAsync(api, budget, _entry.GameDomain, _entry.NexusModId.Value, _visible.Token);
    }

    private async Task ReadAsync(NexusApiClient api, SemaphoreSlim budget, string domain, long modId, CancellationToken ct)
    {
        try
        {
            await budget.WaitAsync(ct);
            try
            {
                var result = await api.GetModDisplayAsync(domain, modId, ct);
                if (!ct.IsCancellationRequested)
                    Apply(result);
            }
            finally { budget.Release(); }
        }
        catch (NexusApiReadException denied) when (!ct.IsCancellationRequested)
        {
            _knownAdult |= denied.IsKnownAdult;
            NotifyDisplay();
        }
        catch (Exception failure) when (failure is NexusApiReadException or NexusAuthenticatedFeatureUnavailableException
            or OperationCanceledException) { /* Neutral row remains. */ }
    }

    private void Apply(NexusModDisplaySnapshot result)
    {
        if (!result.IsAdult || !result.IsCurrent() || result.Metadata.ModId != _entry.NexusModId ||
            !string.Equals(result.Metadata.GameDomain, _entry.GameDomain, StringComparison.OrdinalIgnoreCase))
            return;
        _knownAdult = true;
        _display = result;
        _revocation.Dispose();
        _revocation = NexusBrowserProtectedDisplay.Watch(result.Revocation, () =>
        {
            if (!ReferenceEquals(_display, result))
                return;
            _display = null;
            NotifyDisplay();
        });
        NotifyDisplay();
    }

    internal void Deactivate()
    {
        _visible?.Cancel();
        _visible?.Dispose();
        _visible = null;
        _revocation.Dispose();
        _display = null;
        NotifyDisplay();
    }

    private void EntryChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(DownloaderEntry.Name) or nameof(DownloaderEntry.Author) or
            nameof(DownloaderEntry.Category) or nameof(DownloaderEntry.Version))
            OnPropertyChanged(args.PropertyName);
        else if (args.PropertyName is nameof(DownloaderEntry.Source) or nameof(DownloaderEntry.NexusModId) or nameof(DownloaderEntry.GameDomain))
        {
            _knownAdult = false;
            Deactivate();
        }
    }

    private void NotifyDisplay()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Author));
        OnPropertyChanged(nameof(Category));
        OnPropertyChanged(nameof(Version));
    }

    public void Dispose()
    {
        _entry.PropertyChanged -= EntryChanged;
        Deactivate();
    }
}

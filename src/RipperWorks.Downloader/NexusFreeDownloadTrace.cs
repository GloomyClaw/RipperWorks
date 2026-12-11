using System.Globalization;

namespace RipperWorks.Downloader;

internal enum NexusFreeDownloadStage
{
    WebViewDownloadEvent,
    WebViewDirectCanceled,
    WebViewNxmEvent,
    PlannedActivationReceived,
    PlannedEntryNoLongerCurrent,
    NxmInvalidOrExpired,
    PlannedIdentityRejected,
    PlannedIdentityMatched,
    FreeProofAndAccountAccepted,
    CheckingProviderClassification,
    ReadingProviderMod,
    CheckingProviderFile,
    ProviderIdentityVerified,
    OAuthDownloadLinkRequest,
    OAuthDownloadLinkResponse,
    SignedLinkAccepted,
    ApiFailure,
    NoAuthorizedSession,
    AdmissionCanceled
}

// In-memory observer for the synthetic workflow fixture. No runtime owner
// installs it or persists its stages; input carries no URLs or credentials.
internal sealed class NexusFreeDownloadTrace
{
    private const int Capacity = 96;
    private readonly object _gate = new();
    private readonly List<string> _lines = new(Capacity);
    private int _dropped;

    internal void Record(NexusFreeDownloadStage stage, int? httpStatus = null,
        NexusApiReadFailure? reason = null)
    {
        lock (_gate)
        {
            if (_lines.Count == Capacity)
            {
                if (_dropped < int.MaxValue)
                    _dropped++;
                return;
            }
            _lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"{_lines.Count + 1:D2}|{stage}|{httpStatus?.ToString(CultureInfo.InvariantCulture) ?? "-"}|{reason?.ToString() ?? "-"}"));
        }
    }

    internal string[] Snapshot()
    {
        lock (_gate)
            return [.. _lines, $"DROPPED={_dropped.ToString(CultureInfo.InvariantCulture)}"];
    }
}

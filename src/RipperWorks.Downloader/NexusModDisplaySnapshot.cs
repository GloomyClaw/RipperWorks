using RipperWorks.Core;

namespace RipperWorks.Downloader;

// Presentation only. The protected response must not become a shortlist/catalog/queue record
// or authority for another route. The cancellation token belongs to the issuing OAuth account.
internal sealed record NexusModDisplaySnapshot(
    NexusModMetadata Metadata,
    CancellationToken SessionCancellation = default,
    bool IsAdult = false,
    CancellationToken Revocation = default)
{
    internal bool HasVerifiedFiles { get; init; }

    internal bool IsCurrent() =>
        !SessionCancellation.IsCancellationRequested && !Revocation.IsCancellationRequested;
}

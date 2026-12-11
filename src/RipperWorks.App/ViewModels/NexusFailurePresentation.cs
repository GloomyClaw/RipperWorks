using System.Net;
using System.Net.Http;
using RipperWorks.Core;
using RipperWorks.Downloader;

namespace RipperWorks.App.ViewModels;

internal static class NexusFailurePresentation
{
    internal static bool IsKnownAdult(NexusApiReadFailure? reason) =>
        reason is NexusApiReadFailure.Restricted or NexusApiReadFailure.AdultPreferenceDisabled;

    internal static bool IsContentRestriction(NexusApiReadFailure? reason) =>
        IsKnownAdult(reason) || reason is NexusApiReadFailure.UnknownClassification or NexusApiReadFailure.LegalRestriction;

    internal static bool IsContentRestriction(NexusApiReadException failure) =>
        failure.IsKnownAdult || IsContentRestriction(failure.Reason);

    internal static string FileOperationKey(Exception failure) =>
        failure is NexusApiReadException { Reason: NexusApiReadFailure.Restricted }
            ? "NexusReadFilePermissionUnverified" : Key(failure);

    internal static string Key(Exception failure) => failure switch
    {
        NexusApiReadException api => api.Reason switch
        {
            NexusApiReadFailure.Unauthorized => "NexusAuthenticatedFunctionUnavailable",
            NexusApiReadFailure.Forbidden => "NexusReadAccessDenied",
            NexusApiReadFailure.Restricted => "NexusReadRestrictedRoot",
            NexusApiReadFailure.AdultPreferenceDisabled => "NexusReadAdultPreferenceDisabled",
            NexusApiReadFailure.LegalRestriction => "NexusReadLegalRestriction",
            NexusApiReadFailure.UnknownClassification => "NexusReadUnknownClassification",
            NexusApiReadFailure.NotFound => "NexusReadNotFound",
            NexusApiReadFailure.Unavailable => "NexusReadNetworkUnavailable",
            NexusApiReadFailure.RateLimited => "NexusReadRateLimited",
            NexusApiReadFailure.InvalidResponse => "NexusReadInvalidResponse",
            NexusApiReadFailure.DownloadAdmissionExpired => "NexusDownloadFreshActivation",
            NexusApiReadFailure.DownloadAdmissionRejected => "NexusDownloadRequestRejected",
            NexusApiReadFailure.DownloadAccountMismatch => "NexusDownloadAccountMismatch",
            _ => "NexusBrowserPanelMetadataError"
        },
        NexusAuthenticatedFeatureUnavailableException or OperationCanceledException => "NexusAuthenticatedFunctionUnavailable",
        HttpRequestException http => http.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "NexusAuthenticatedFunctionUnavailable",
            HttpStatusCode.Forbidden => "NexusReadAccessDenied",
            HttpStatusCode.NotFound => "NexusReadNotFound",
            HttpStatusCode.TooManyRequests => "NexusReadRateLimited",
            _ => "NexusReadNetworkUnavailable"
        },
        _ => "NexusBrowserPanelMetadataError"
    };
}

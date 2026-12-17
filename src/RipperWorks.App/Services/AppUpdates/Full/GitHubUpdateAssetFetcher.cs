using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed class GitHubUpdateAssetFetcher(HttpClient client)
{
    internal async Task<byte[]> ReadAsync(GitHubReleaseAsset asset, int maximumBytes, CancellationToken token)
    {
        using var response = await OpenAsync(asset, token).ConfigureAwait(false);
        var result = await GitHubReleaseClient.ReadLimitedAsync(response.Content, maximumBytes, token).ConfigureAwait(false);
        if (result.LongLength != asset.Size)
            throw new InvalidDataException("UpdateAssetSize");
        return result;
    }

    internal async Task DownloadAsync(GitHubReleaseAsset asset, string destination, string expectedHash,
        IProgress<int>? progress, CancellationToken token)
    {
        using var response = await OpenAsync(asset, token).ConfigureAwait(false);
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(UpdateLocalPath.Require(destination), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long length = 0;
        var priorPercent = -1;
        while (true)
        {
            var read = await source.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0)
                break;
            length += read;
            if (length > asset.Size)
                throw new InvalidDataException("UpdateAssetSize");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            digest.AppendData(buffer.AsSpan(0, read));
            var percent = (int)(100 * length / asset.Size);
            if (percent != priorPercent)
                progress?.Report(priorPercent = percent);
        }
        if (length != asset.Size || Convert.ToHexString(digest.GetHashAndReset()) != expectedHash)
            throw new InvalidDataException("UpdateArchiveDigest");
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> OpenAsync(GitHubReleaseAsset asset, CancellationToken token)
    {
        if (asset.Id <= 0 || asset.Size <= 0)
            throw new InvalidDataException("UpdateAssetIdentity");
        using var request = GitHubReleaseClient.Request(new Uri($"{GitHubRelease.Api}/releases/assets/{asset.Id}"),
            "application/octet-stream");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Found)
        {
            var next = response.Headers.Location;
            response.Dispose();
            if (!TrustedDelivery(next))
                throw new InvalidDataException("UpdateAssetOrigin");
            using var delivery = GitHubReleaseClient.Request(next!, "application/octet-stream");
            response = await client.SendAsync(delivery, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is { } length && length != asset.Size ||
            response.Content.Headers.ContentEncoding.Count != 0)
        {
            response.Dispose();
            throw new InvalidDataException("UpdateAssetResponse");
        }
        return response;
    }

    private static bool TrustedDelivery(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
        UserInfo.Length: 0, Fragment.Length: 0, OriginalString.Length: <= 8192 } &&
        uri.IdnHost == "release-assets.githubusercontent.com" &&
        uri.AbsolutePath.StartsWith("/github-production-release-asset-", StringComparison.Ordinal);
}

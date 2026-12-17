using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal enum ReleaseCheckIssue { None, Offline, TimedOut, RateLimited, InvalidResponse }
internal sealed record ReleaseCheckResult(GitHubRelease? Release, ReleaseCheckIssue Issue);

internal sealed class GitHubReleaseClient(HttpClient client, TimeProvider clock, TimeSpan timeout)
{
    internal static readonly Uri Latest = new(GitHubRelease.Api + "/releases/latest");
    private EntityTagHeaderValue? _etag;
    private GitHubRelease? _cached;
    private DateTimeOffset _holdUntil;

    internal static HttpClient NewClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        DefaultProxyCredentials = null,
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        MaxResponseHeadersLength = 32
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal async Task<ReleaseCheckResult> CheckAsync(CancellationToken cancellationToken, bool freshOrigin = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (clock.GetUtcNow() < _holdUntil)
            return new(null, ReleaseCheckIssue.RateLimited);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var request = Request(Latest, "application/vnd.github+json");
        if (freshOrigin)
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true, MaxAge = TimeSpan.Zero };
        else if (_etag is not null)
            request.Headers.IfNoneMatch.Add(_etag);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                SetBackoff(response);
                return new(null, ReleaseCheckIssue.RateLimited);
            }
            if (!freshOrigin && response.StatusCode == HttpStatusCode.NotModified && _etag is not null && _cached is not null)
                return new(_cached, ReleaseCheckIssue.None);
            if (response.StatusCode != HttpStatusCode.OK)
                return new(null, ReleaseCheckIssue.InvalidResponse);
            if (freshOrigin && (response.Headers.Date is not { } date ||
                (date - clock.GetUtcNow()).Duration() > TimeSpan.FromMinutes(5) ||
                response.Headers.Age is { } age && age > TimeSpan.FromMinutes(1)))
                return new(null, ReleaseCheckIssue.InvalidResponse);
            var bytes = await ReadLimitedAsync(response.Content, 128 * 1024, deadline.Token).ConfigureAwait(false);
            var release = GitHubRelease.Parse(bytes);
            if (!freshOrigin)
            {
                _etag = response.Headers.ETag is { Tag.Length: <= 256 } tag ? tag : null;
                _cached = release;
            }
            return new(release, ReleaseCheckIssue.None);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(null, ReleaseCheckIssue.TimedOut);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new(null, ReleaseCheckIssue.Offline);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new(null, ReleaseCheckIssue.InvalidResponse);
        }
    }

    internal static HttpRequestMessage Request(Uri uri, string accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.UserAgent.ParseAdd("RipperWorks-AppUpdate/1.0");
        if (uri.Host == "api.github.com")
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        return request;
    }

    internal static async Task<byte[]> ReadLimitedAsync(HttpContent content, int maximum, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maximum)
            throw new JsonException();
        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var target = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var length = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (length == 0)
                return target.ToArray();
            if (target.Length + length > maximum)
                throw new JsonException();
            target.Write(buffer, 0, length);
        }
    }

    private void SetBackoff(HttpResponseMessage response)
    {
        var now = clock.GetUtcNow();
        var reset = response.Headers.RetryAfter?.Date;
        var seconds = response.Headers.RetryAfter?.Delta?.TotalSeconds;
        if (reset is null && seconds is null && response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
            long.TryParse(values.FirstOrDefault(), out var epoch) && epoch is > 0 and <= 253402300799)
            reset = DateTimeOffset.FromUnixTimeSeconds(epoch);
        _holdUntil = now.AddSeconds(Math.Clamp(seconds ?? (reset - now)?.TotalSeconds ?? 60, 60, 3600));
    }
}

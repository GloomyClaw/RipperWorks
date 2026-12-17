using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace RipperWorks.App.Services.OfficialLanguages;

internal sealed class LanguageCatalogHttp(HttpClient client, TimeProvider clock)
{
    private const string Api = "https://api.github.com/repos/" + SignedLanguageCatalog.Repository;
    private const string GitRef = "refs/heads/" + SignedLanguageCatalog.Branch;
    internal static readonly Uri BranchUri = new(Api + "/git/ref/heads/" + SignedLanguageCatalog.Branch);
    private DateTimeOffset _retryAfter;

    internal static HttpClient CreateClient(HttpMessageHandler? fixture = null) => new(fixture ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, Credentials = null, PreAuthenticate = false,
        ActivityHeadersPropagator = null, ConnectTimeout = TimeSpan.FromSeconds(8)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal async Task<string> ResolveCommitAsync(CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await ReadAsync(BranchUri, accept: "application/vnd.github+json", buffer, 16 * 1024, exact: false,
            checkFreshness: true, progress: null, token).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
                new JsonDocumentOptions { MaxDepth = 5 });
            var root = LanguagePackageParser.ReadObject(json.RootElement, 8);
            var target = LanguagePackageParser.ReadObject(root.GetValueOrDefault("object"), 8);
            var sha = LanguagePackageParser.Text(target, "sha", 40);
            if (LanguagePackageParser.Text(root, "ref", 80) != GitRef ||
                LanguagePackageParser.Text(target, "type", 20) != "commit" || !IsCommit(sha))
                throw new OfficialLanguageException(OfficialLanguageIssue.InvalidCatalog);
            return sha;
        }
        catch (Exception ex) when (ex is JsonException or LanguagePackageException or InvalidOperationException)
        { throw new OfficialLanguageException(OfficialLanguageIssue.InvalidCatalog); }
    }

    internal async Task<byte[]> ReadCatalogFileAsync(string commit, bool signature, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await ReadAsync(ContentUri(commit, signature ? "catalog.v1.sig" : "catalog.v1.json"),
            "application/vnd.github.raw+json", buffer, signature ? 64 : SignedLanguageCatalog.MaximumBytes,
            exact: signature, checkFreshness: false, progress: null, token).ConfigureAwait(false);
        return buffer.ToArray();
    }

    internal Task ReadPackageAsync(string commit, OfficialLanguageEntry entry, Stream destination,
        IProgress<int>? progress, CancellationToken token)
    {
        if (entry.Artifact != $"packages/{entry.Id}/{entry.Version.ToString(3)}.json" ||
            RipperWorks.Core.SupportedLanguages.Normalize(entry.Id) != entry.Id)
            throw new OfficialLanguageException(OfficialLanguageIssue.UnsafeRoute);
        return ReadAsync(ContentUri(commit, entry.Artifact), "application/vnd.github.raw+json", destination,
            entry.Size, exact: true, checkFreshness: false, progress, token);
    }

    internal static Uri ContentUri(string commit, string path)
    {
        if (!IsCommit(commit))
            throw new OfficialLanguageException(OfficialLanguageIssue.UnsafeRoute);
        return new($"{Api}/contents/{path}?ref={commit}");
    }

    private async Task ReadAsync(Uri route, string accept, Stream output, int limit, bool exact,
        bool checkFreshness, IProgress<int>? progress, CancellationToken token)
    {
        if (clock.GetUtcNow() < _retryAfter)
            throw new OfficialLanguageException(OfficialLanguageIssue.RateLimited);
        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.UserAgent.ParseAdd("RipperWorks-LanguageCatalog/1");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true, MaxAge = TimeSpan.Zero };
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.RequestMessage is { } actual && actual.RequestUri != route || (int)response.StatusCode is >= 300 and < 400)
                throw new OfficialLanguageException(OfficialLanguageIssue.UnsafeRoute);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.Forbidden &&
                response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0"))
            {
                var now = clock.GetUtcNow();
                var retry = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - now ?? TimeSpan.FromMinutes(1);
                _retryAfter = now.AddSeconds(Math.Clamp(retry.TotalSeconds, 1, 3600));
                throw new OfficialLanguageException(OfficialLanguageIssue.RateLimited);
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw new OfficialLanguageException(OfficialLanguageIssue.Unavailable);
            if (checkFreshness && (response.Headers.Date is not { } date ||
                (clock.GetUtcNow() - date).Duration() > TimeSpan.FromMinutes(5) ||
                response.Headers.Age is { } age && (age < TimeSpan.Zero || age > TimeSpan.FromMinutes(1))))
                throw new OfficialLanguageException(OfficialLanguageIssue.StaleOrigin);
            if (response.Content.Headers.ContentLength is long length && (length > limit || length < 0))
                throw new OfficialLanguageException(OfficialLanguageIssue.TooLarge);
            if (exact && response.Content.Headers.ContentLength is long declared && declared != limit)
                throw new OfficialLanguageException(OfficialLanguageIssue.BadPackage);

            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            int total = 0, last = -1;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit - total + 1)), token).ConfigureAwait(false);
                if (read == 0) break;
                if (read > limit - total) throw new OfficialLanguageException(OfficialLanguageIssue.TooLarge);
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                total += read;
                if (progress is not null && total * 100 / limit != last)
                    progress.Report(last = total * 100 / limit);
            }
            if (exact && total != limit)
                throw new OfficialLanguageException(OfficialLanguageIssue.BadPackage);
        }
        catch (HttpRequestException) { throw new OfficialLanguageException(OfficialLanguageIssue.Offline); }
    }

    private static bool IsCommit(string value) => value.Length == 40 && value.Any(ch => ch != '0') &&
        value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}

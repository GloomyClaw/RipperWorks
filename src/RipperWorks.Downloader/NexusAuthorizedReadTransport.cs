using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RipperWorks.Core;

namespace RipperWorks.Downloader;

internal enum NexusApiRead
{
    Mod, Files, File, ScopedVersion, Versions, GraphMod, GraphFiles, FreeDownloadLink,
    V3Mod, V3ModFiles, V3DependencyRanges, GraphAdultPreference, V3ProtectedMod, GraphFileProbeSelector,
    GraphProtectedLegacyRequirements
}

internal enum NexusApiReadFailure
{
    Unauthorized, Forbidden, RateLimited, Unavailable, InvalidResponse, Restricted,
    UnknownClassification, NotFound, DownloadAdmissionRejected, DownloadAdmissionExpired, DownloadAccountMismatch,
    AdultPreferenceDisabled, LegalRestriction
}

internal sealed class NexusApiReadException(NexusApiReadFailure reason, bool isKnownAdult = false) :
    HttpRequestException("Nexus read failed: " + reason + ".", null, reason switch
    {
        NexusApiReadFailure.Unauthorized => HttpStatusCode.Unauthorized,
        NexusApiReadFailure.Forbidden => HttpStatusCode.Forbidden,
        NexusApiReadFailure.RateLimited => HttpStatusCode.TooManyRequests,
        NexusApiReadFailure.NotFound => HttpStatusCode.NotFound,
        NexusApiReadFailure.LegalRestriction => HttpStatusCode.UnavailableForLegalReasons,
        _ => null
    })
{
    internal NexusApiReadFailure Reason { get; } = reason;
    internal bool IsKnownAdult { get; } = isKnownAdult;
}

internal sealed class NexusApiAuthorization(string bearer, CancellationToken sessionCancellation, string? subject = null)
{
    internal string Bearer { get; } = bearer;
    internal CancellationToken SessionCancellation { get; } = sessionCancellation;
    internal string? Subject { get; } = subject;
}

internal sealed class NexusAuthorizedReadTransport(
    HttpClient client, Func<CancellationToken, Task<NexusApiAuthorization?>> acquire)
{
    internal const string GameDomain = "cyberpunk2077";
    internal const long GameId = 3333;
    private const string Origin = "https://api.nexusmods.com";
    private const string Mods = "/v1/games/" + GameDomain + "/mods/";
    private const int MaxBody = 8 * 1024 * 1024;
    private long _retryAfter;
    private long _adultReadRetryAfter;
    internal NexusSessionDisplayAccess DisplayAccess { get; } = new();

    internal async Task<Operation> BeginAsync(CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        CheckCooldown();
        var authorization = await acquire(caller).ConfigureAwait(false)
            ?? throw new NexusAuthenticatedFeatureUnavailableException();
        authorization.SessionCancellation.ThrowIfCancellationRequested();
        DisplayAccess.ObserveGeneration(authorization.SessionCancellation);
        return new Operation(this, authorization);
    }

    internal sealed class Operation(NexusAuthorizedReadTransport transport, NexusApiAuthorization authorization,
        long? resource = null, CancellationToken resourceAccess = default)
    {
        internal CancellationToken SessionCancellation => authorization.SessionCancellation;
        internal bool HasAccount => !string.IsNullOrWhiteSpace(authorization.Subject);
        internal NexusSessionDisplayAccess DisplayAccess => transport.DisplayAccess;
        internal Operation ForResource(long modId, CancellationToken access) => new(transport, authorization, modId, access);

        internal void RequireAdmissionAccount(NxmLink link)
        {
            authorization.SessionCancellation.ThrowIfCancellationRequested();
            if (link.UserId is { } account &&
                !string.Equals(authorization.Subject, account.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                throw new NexusApiReadException(NexusApiReadFailure.DownloadAccountMismatch);
        }

        internal async Task<T> ReadAsync<T>(NexusApiRead read, long id, long fileId, string? opaqueId,
            Func<JsonElement, T> parse, CancellationToken caller)
        {
            try
            {
                using var lifetime = resourceAccess.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(caller, resourceAccess) : null;
                return await transport.ReadAsync(authorization, read, id, fileId, opaqueId, parse, lifetime?.Token ?? caller)
                    .ConfigureAwait(false);
            }
            catch (NexusApiReadException failure)
            {
                DisplayAccess.Reject(SessionCancellation, read, resource ?? (read is NexusApiRead.GraphMod or
                    NexusApiRead.V3ProtectedMod or NexusApiRead.Mod ? id : null), failure.Reason);
                throw;
            }
        }

        internal async Task<Uri> ReadFreeDownloadLinkAsync(NxmLink link, CancellationToken caller, NexusFreeDownloadTrace? trace)
        {
            try
            {
                return await transport.ReadAsync(authorization, NexusApiRead.FreeDownloadLink, link.ModId, link.FileId,
                    null, NexusReadResponse.FreeDownloadLink, caller, link, trace).ConfigureAwait(false);
            }
            catch (NexusApiReadException failure)
            {
                DisplayAccess.Reject(SessionCancellation, NexusApiRead.FreeDownloadLink, link.ModId, failure.Reason);
                throw;
            }
        }
    }

    // This is not a general URL/token service: callers can supply only typed route parameters.
    private async Task<T> ReadAsync<T>(NexusApiAuthorization authorization, NexusApiRead read,
        long id, long fileId, string? opaqueId,
        Func<JsonElement, T> parse, CancellationToken caller, NxmLink? admission = null,
        NexusFreeDownloadTrace? trace = null)
    {
        caller.ThrowIfCancellationRequested();
        authorization.SessionCancellation.ThrowIfCancellationRequested();
        var adultRead = read is NexusApiRead.GraphAdultPreference or NexusApiRead.V3ProtectedMod;
        CheckCooldown(adultRead);
        using var request = CreateRequest(read, id, fileId, opaqueId, admission);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller, authorization.SessionCancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        budget.Token.ThrowIfCancellationRequested();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authorization.Bearer);
        try
        {
            trace?.Record(NexusFreeDownloadStage.OAuthDownloadLinkRequest);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
                .ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            trace?.Record(NexusFreeDownloadStage.OAuthDownloadLinkResponse, (int)response.StatusCode);
            if (response.StatusCode != HttpStatusCode.OK)
                throw Reject(response, admission is not null, adultRead);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json",
                    StringComparison.OrdinalIgnoreCase) || response.Content.Headers.ContentLength > MaxBody)
                throw Invalid();
            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            using var document = await ReadDocumentAsync(stream, budget.Token).ConfigureAwait(false);
            var result = parse(document.RootElement);
            budget.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested ||
            authorization.SessionCancellation.IsCancellationRequested) { throw new OperationCanceledException(); }
        catch (OperationCanceledException) { throw new NexusApiReadException(NexusApiReadFailure.Unavailable); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw Invalid(); }
        catch (Exception ex) when (ex is IOException or HttpRequestException and not NexusApiReadException)
        {
            throw new NexusApiReadException(NexusApiReadFailure.Unavailable);
        }
    }

    private void CheckCooldown(bool adultRead = false)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now < Interlocked.Read(ref _retryAfter) ||
            adultRead && now < Interlocked.Read(ref _adultReadRetryAfter))
            throw new NexusApiReadException(NexusApiReadFailure.RateLimited);
    }

    private NexusApiReadException Reject(HttpResponseMessage response, bool isFreeAdmission, bool adultRead)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var now = DateTimeOffset.UtcNow;
            var retry = response.Headers.RetryAfter;
            var seconds = retry?.Delta?.TotalSeconds ?? (retry?.Date - now)?.TotalSeconds ?? 30;
            var retryAt = now.ToUnixTimeSeconds() + (long)Math.Clamp(seconds, 1, 300);
            // Backoff for the protected display route must not disable ordinary mod operations.
            if (adultRead)
                Interlocked.Exchange(ref _adultReadRetryAfter, retryAt);
            else
                Interlocked.Exchange(ref _retryAfter, retryAt);
        }
        return new NexusApiReadException(response.StatusCode switch
        {
            HttpStatusCode.Gone when isFreeAdmission => NexusApiReadFailure.DownloadAdmissionExpired,
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity when isFreeAdmission =>
                NexusApiReadFailure.DownloadAdmissionRejected,
            HttpStatusCode.Unauthorized => NexusApiReadFailure.Unauthorized,
            HttpStatusCode.Forbidden => NexusApiReadFailure.Forbidden,
            HttpStatusCode.UnavailableForLegalReasons => NexusApiReadFailure.LegalRestriction,
            HttpStatusCode.TooManyRequests => NexusApiReadFailure.RateLimited,
            HttpStatusCode.NotFound => NexusApiReadFailure.NotFound,
            _ => NexusApiReadFailure.Unavailable
        });
    }

    private static async Task<JsonDocument> ReadDocumentAsync(Stream stream, CancellationToken token)
    {
        using var data = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0)
                break;
            if (data.Length + count > MaxBody)
                throw Invalid();
            data.Write(buffer, 0, count);
        }
        return JsonDocument.Parse(data.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
    }

    private static HttpRequestMessage CreateRequest(NexusApiRead read, long id, long fileId,
        string? opaqueId, NxmLink? admission)
    {
        string? query = null;
        var path = read switch
        {
            NexusApiRead.Mod => Mods + Id(id) + ".json",
            NexusApiRead.Files => Mods + Id(id) + "/files.json",
            NexusApiRead.File => Mods + Id(id) + "/files/" + Id(fileId) + ".json",
            NexusApiRead.FreeDownloadLink when admission is not null =>
                Mods + Id(id) + "/files/" + Id(fileId) + "/download_link",
            NexusApiRead.Versions when ValidOpaqueId(opaqueId) => "/v3/mod-files/" + opaqueId + "/versions",
            NexusApiRead.ScopedVersion => "/v3/games/" + GameDomain + "/mod-file-versions/" + Id(id),
            NexusApiRead.V3Mod or NexusApiRead.V3ProtectedMod => "/v3/games/" + GameDomain + "/mods/" + Id(id),
            NexusApiRead.V3ModFiles when ValidOpaqueId(opaqueId) => "/v3/mods/" + opaqueId + "/files",
            NexusApiRead.V3DependencyRanges when ValidOpaqueId(opaqueId) =>
                "/v3/mod-file-versions/" + opaqueId + "/dependencies/ranges",
            NexusApiRead.GraphMod or NexusApiRead.GraphFiles or NexusApiRead.GraphAdultPreference or
                NexusApiRead.GraphFileProbeSelector or NexusApiRead.GraphProtectedLegacyRequirements => "/v2/graphql",
            _ => throw Invalid()
        };
        if (read is NexusApiRead.GraphMod or NexusApiRead.GraphFiles or NexusApiRead.GraphFileProbeSelector)
        {
            var args = $"gameId: \"{GameId.ToString(CultureInfo.InvariantCulture)}\", modId: \"{Id(id)}\"";
            query = read switch
            {
                NexusApiRead.GraphMod => $"query ModClassification {{ mod({args}) {{ gameId modId adultContent game {{ id domainName }} version }} }}",
                NexusApiRead.GraphFileProbeSelector => $"query FileProbeSelector {{ mod({args}) {{ gameId modId adultContent game {{ id domainName }} version legacyModRequirementsEnabled }} }}",
                _ => $"query ModFiles {{ modFiles({args}) {{ game {{ id domainName }} fileId modId version category categoryId name date size }} }}"
            };
        }
        else if (read == NexusApiRead.GraphAdultPreference)
            query = "query AdultPreference { preferences { adult } }";
        else if (read == NexusApiRead.GraphProtectedLegacyRequirements && fileId is >= 0 and < 5000)
            query = $"query ProtectedLegacyRequirements {{ mod(gameId: \"3333\", modId: \"{Id(id)}\") {{ " +
                "gameId modId adultContent version game { id domainName } legacyModRequirementsEnabled modRequirements { " +
                $"nexusRequirements(offset: {fileId.ToString(CultureInfo.InvariantCulture)}, count: 50) {{ " +
                "nodes { id gameId modId modName notes url externalRequirement } nodesCount totalCount } } } }";
        else if (read == NexusApiRead.GraphProtectedLegacyRequirements)
            throw Invalid();
        var admissionQuery = "";
        if (admission is not null)
        {
            RequireFreeAdmission(admission);
            admissionQuery = "?key=" + Uri.EscapeDataString(admission.Key) +
                "&expires=" + admission.Expires.ToString(CultureInfo.InvariantCulture);
        }
        var uri = new Uri(Origin + path + admissionQuery, UriKind.Absolute);
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != "api.nexusmods.com" || uri.Port != 443 ||
            uri.AbsolutePath != path || uri.UserInfo.Length != 0 || uri.Query != admissionQuery || uri.Fragment.Length != 0)
            throw Invalid();
        var request = new HttpRequestMessage(query is null ? HttpMethod.Get : HttpMethod.Post, uri);
        request.Headers.Accept.ParseAdd("application/json");
        NexusClientIdentity.ApplyHeaders(request);
        if (query is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        return request;
    }

    private static string Id(long id) => id > 0 ? id.ToString(CultureInfo.InvariantCulture) : throw Invalid();
    internal static bool ValidOpaqueId(string? id) =>
        id is { Length: > 0 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static void RequireFreeAdmission(NxmLink link)
    {
        if (!string.Equals(link.GameDomain, GameDomain, StringComparison.OrdinalIgnoreCase) ||
            link.ModId <= 0 || link.FileId <= 0 || link.Key is not { Length: > 0 and <= 2048 } ||
            link.Key.Any(c => c is <= ' ' or >= '\u007f') || link.Expires is <= 0 or > 253402300799L)
            throw new NexusApiReadException(NexusApiReadFailure.DownloadAdmissionRejected);
        if (link.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new NexusApiReadException(NexusApiReadFailure.DownloadAdmissionExpired);
    }

    internal static NexusApiReadException Invalid() => new(NexusApiReadFailure.InvalidResponse);
}

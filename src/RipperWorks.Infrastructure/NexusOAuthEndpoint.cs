using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace RipperWorks.Infrastructure;

internal enum NexusOAuthFailure
{
    None, InvalidGrant, Unauthorized, Forbidden, RateLimited, Unavailable,
    Indeterminate, InvalidResponse, Cancelled
}

internal sealed class NexusOAuthTokenSet(string access, string? refresh, int expiresIn)
{
    internal string Access { get; } = access;
    internal string? Refresh { get; } = refresh;
    internal int ExpiresIn { get; } = expiresIn;
}

internal sealed class NexusOAuthAccount(string subject, string? displayName)
{
    internal string Subject { get; } = subject;
    internal string? DisplayName { get; } = displayName;
}

internal interface INexusOAuthEndpoint : IDisposable
{
    Task<(NexusOAuthTokenSet? Tokens, NexusOAuthFailure Error)> ExchangeAsync(
        string code, string verifier, CancellationToken ct);

    Task<(NexusOAuthTokenSet? Tokens, NexusOAuthFailure Error)> RefreshAsync(string value, CancellationToken ct);
    Task<(NexusOAuthAccount? Account, NexusOAuthFailure Error)> UserInfoAsync(string bearer, CancellationToken ct);
}

internal sealed class NexusOAuthEndpoint(HttpClient client, Action<HttpRequestMessage> applyIdentity,
    TimeSpan timeout) : INexusOAuthEndpoint
{
    internal static readonly Uri Token = new("https://users.nexusmods.com/oauth/token");
    internal static readonly Uri UserInfo = new("https://users.nexusmods.com/oauth/userinfo");
    private const int MaxBytes = 256 * 1024;

    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, Credentials = null,
        DefaultProxyCredentials = null, UseProxy = false, ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(6), MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.Zero
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public Task<(NexusOAuthTokenSet? Tokens, NexusOAuthFailure Error)> ExchangeAsync(string code, string verifier,
        CancellationToken ct) => SendAsync(Token, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = NexusOAuthProtocol.ClientId,
            ["redirect_uri"] = NexusOAuthProtocol.Redirect, ["code"] = code, ["code_verifier"] = verifier
        }), null, ParseTokens, ct);

    public Task<(NexusOAuthTokenSet? Tokens, NexusOAuthFailure Error)> RefreshAsync(string value, CancellationToken ct) =>
        SendAsync(Token, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["client_id"] = NexusOAuthProtocol.ClientId, ["refresh_token"] = value
        }), null, ParseTokens, ct);

    public Task<(NexusOAuthAccount? Account, NexusOAuthFailure Error)> UserInfoAsync(string bearer, CancellationToken ct) =>
        SendAsync(UserInfo, null, bearer, ParseAccount, ct);

    private async Task<(T?, NexusOAuthFailure)> SendAsync<T>(
        Uri endpoint, HttpContent? form, string? bearer,
        Func<HttpStatusCode, JsonElement, (T?, NexusOAuthFailure)> parse, CancellationToken ct)
        where T : class
    {
        using var content = form;
        if (ct.IsCancellationRequested)
            return (null, NexusOAuthFailure.Cancelled);
        var post = form is not null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, endpoint)
        {
            Content = form,
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        applyIdentity(request);
        request.Headers.ConnectionClose = true;
        request.Headers.Accept.ParseAdd("application/json");
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        try
        {
            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            var status = response.StatusCode;
            var isTokenError = post && (status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized);
            if (status != HttpStatusCode.OK && !isTokenError)
                return (null, Rejected(status));
            var media = response.Content.Headers.ContentType?.MediaType;
            if ((!string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase) &&
                !(isTokenError && string.Equals(media, "application/problem+json", StringComparison.OrdinalIgnoreCase))) ||
                response.Content.Headers.ContentLength > MaxBytes)
                return (null, NexusOAuthFailure.InvalidResponse);
            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            var bytes = new byte[MaxBytes + 1];
            try
            {
                var offset = 0;
                while (offset < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(offset), budget.Token).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    offset += read;
                }
                if (offset > MaxBytes)
                    return (null, NexusOAuthFailure.InvalidResponse);
                using var body = JsonDocument.Parse(bytes.AsMemory(0, offset), new JsonDocumentOptions { MaxDepth = 16 });
                return parse(status, body.RootElement);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (OperationCanceledException)
        {
            return (null, ct.IsCancellationRequested ? NexusOAuthFailure.Cancelled :
                post ? NexusOAuthFailure.Indeterminate : NexusOAuthFailure.Unavailable);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (null, NexusOAuthFailure.InvalidResponse);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // A POST may already have been processed. The owner must not replay it.
            return (null, post ? NexusOAuthFailure.Indeterminate : NexusOAuthFailure.Unavailable);
        }
    }

    private static NexusOAuthFailure Rejected(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => NexusOAuthFailure.Unauthorized,
        HttpStatusCode.Forbidden => NexusOAuthFailure.Forbidden,
        HttpStatusCode.TooManyRequests => NexusOAuthFailure.RateLimited,
        _ => NexusOAuthFailure.Unavailable
    };

    private static (NexusOAuthTokenSet?, NexusOAuthFailure) ParseTokens(HttpStatusCode status, JsonElement body)
    {
        if (!UniqueObject(body))
            return (null, NexusOAuthFailure.InvalidResponse);
        if (status != HttpStatusCode.OK)
            return (null, Text(body, "error") == "invalid_grant" ? NexusOAuthFailure.InvalidGrant : Rejected(status));
        var access = Text(body, "access_token");
        var refresh = Text(body, "refresh_token");
        if (body.TryGetProperty("error", out _) ||
            !ValidBearer(access) ||
            !string.Equals(Text(body, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
            (body.TryGetProperty("refresh_token", out _) && !ValidRefresh(refresh)) ||
            !body.TryGetProperty("expires_in", out var ttl) || ttl.ValueKind != JsonValueKind.Number ||
            !ttl.TryGetInt32(out var seconds) || seconds <= 0)
            return (null, NexusOAuthFailure.InvalidResponse);
        return (new NexusOAuthTokenSet(access!, refresh, seconds), NexusOAuthFailure.None);
    }

    private static (NexusOAuthAccount?, NexusOAuthFailure) ParseAccount(HttpStatusCode status, JsonElement body)
    {
        if (status != HttpStatusCode.OK || !UniqueObject(body) || body.TryGetProperty("error", out _))
            return (null, NexusOAuthFailure.InvalidResponse);
        var subject = Text(body, "sub");
        if (!ValidDisplayField(subject, 512))
            return (null, NexusOAuthFailure.InvalidResponse);
        var name = Text(body, "name") ?? Text(body, "preferred_username");
        return (new NexusOAuthAccount(subject!, ValidDisplayField(name, 160) ? name : null), NexusOAuthFailure.None);
    }

    private static bool ValidDisplayField(string? text, int bound) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= bound && !text.Any(char.IsControl);

    internal static bool ValidRefresh(string? text) =>
        text is { Length: > 0 and <= 8192 } && !text.Any(char.IsControl);

    private static bool ValidBearer(string? text) =>
        text is { Length: > 0 and <= 16384 } && text[0] != '=' &&
        text.TrimEnd('=').All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/');

    private static bool UniqueObject(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return body.EnumerateObject().All(field => names.Add(field.Name));
    }

    private static string? Text(JsonElement body, string name) =>
        body.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    public void Dispose() => client.Dispose();
}

#if RW_LANGUAGES_TEST_FIXTURE
using System.IO;
using System.Net;
using System.Net.Http;

namespace RipperWorks.App.Services.OfficialLanguages;

// Test-only assembly source. No runtime switch or real network fallback.
internal sealed class SyntheticLanguageFeed(string dataRoot) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var fixture = Path.GetFullPath(Path.Combine(dataRoot, "LanguageDemo"));
        var route = request.RequestUri;
        string? path = null;
        if (route == LanguageCatalogHttp.BranchUri)
            path = Path.Combine(fixture, "branch.json");
        else if (route is { Scheme: "https", Host: "api.github.com" } &&
            route.AbsolutePath.StartsWith("/repos/GloomyClaw/RipperWorks/contents/", StringComparison.Ordinal) &&
            route.Query.Length == 45 && route.Query.StartsWith("?ref=", StringComparison.Ordinal))
        {
            var commit = route.Query[5..];
            var relative = route.AbsolutePath["/repos/GloomyClaw/RipperWorks/contents/".Length..];
            var components = relative.Split('/');
            if (commit.All(IsHex) && components.All(part => part is not ("" or "." or "..") &&
                part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-')))
                path = Path.Combine(fixture, "snapshots", commit, Path.Combine(components));
        }
        if (path is null || !File.Exists(LanguageCatalogLedger.Safe(path)))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) };
        result.Headers.Date = DateTimeOffset.UtcNow;
        return Task.FromResult(result);
    }

    private static bool IsHex(char c) => c is >= 'a' and <= 'f' or >= '0' and <= '9';
}
#endif

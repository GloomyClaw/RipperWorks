#if RW_UPDATES_TEST_FIXTURE
using System.IO;
using System.Net;
using System.Net.Http;

namespace RipperWorks.App.Services.AppUpdates;

// Neither the type nor a test switch is included in an ordinary Full publish.
internal sealed class SyntheticUpdateFeed(string dataRoot) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var fixture = Path.Combine(dataRoot, "AppUpdates", "test-latest.json");
        if (request.RequestUri == GitHubReleaseClient.Latest && File.Exists(fixture))
        {
            var bytes = await UpdateDisk.ReadAsync(fixture, 128 * 1024, cancellationToken).ConfigureAwait(false);
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            result.Headers.Date = DateTimeOffset.UtcNow;
            return result;
        }
        for (var id = 1; id <= 3; id++)
        {
            if (request.RequestUri != new Uri($"{GitHubRelease.Api}/releases/assets/{id}"))
                continue;
            var path = UpdateLocalPath.Require(Path.Combine(dataRoot, "AppUpdates", "fixture-asset-" + id));
            if (File.Exists(path))
                return new(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) };
        }
        return new(HttpStatusCode.NotFound);
    }
}
#endif

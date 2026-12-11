using System.Net;
using System.Net.Http.Headers;
using RipperWorks.Core;

namespace RipperWorks.Downloader;

public sealed class HttpDownloadTransport(HttpClient client)
    : IDownloadTransport
{
    internal HttpClient? SignedTransferClient { get; init; }

    public async Task<DownloadTransportResponse> OpenReadAsync(
        Uri uri,
        long offset,
        CancellationToken cancellationToken = default) =>
        await OpenCoreAsync(client, uri, offset, cancellationToken).ConfigureAwait(false);

    internal Task<DownloadTransportResponse> OpenSignedReadAsync(Uri uri, long offset, CancellationToken cancellationToken)
    {
        if (!NexusReadResponse.IsValidDownloadUri(uri) || SignedTransferClient is null ||
            SignedTransferClient.DefaultRequestHeaders.Authorization is not null)
            throw new IOException("The temporary Nexus download transport is unavailable.");
        return OpenCoreAsync(SignedTransferClient, uri, offset, cancellationToken);
    }

    private static async Task<DownloadTransportResponse> OpenCoreAsync(HttpClient transport,
        Uri uri, long offset, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (offset > 0)
            request.Headers.Range = new RangeHeaderValue(offset, null);
        var response = await transport.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        try
        {
            response.EnsureSuccessStatusCode();
            var rangeAccepted = response.StatusCode == HttpStatusCode.PartialContent;
            var total = response.Content.Headers.ContentRange?.Length ??
                (response.Content.Headers.ContentLength is { } length
                    ? length + (rangeAccepted ? offset : 0)
                    : null);
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var name = response.Content.Headers.ContentDisposition?.FileNameStar ??
                response.Content.Headers.ContentDisposition?.FileName;
            return new(new ResponseOwnedStream(stream, response), total, rangeAccepted, name?.Trim().Trim('"'));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private sealed class ResponseOwnedStream(
        Stream inner,
        HttpResponseMessage response) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) =>
            inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) =>
            inner.Write(buffer, offset, count);
        public override Task FlushAsync(CancellationToken token) =>
            inner.FlushAsync(token);
        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken token = default) =>
            inner.ReadAsync(buffer, token);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            response.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}

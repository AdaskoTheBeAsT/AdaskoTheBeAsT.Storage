using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.Box;

internal sealed class BoxProgressStreamContent : HttpContent
{
#pragma warning disable CA2213 // Caller owns and disposes the source stream.
    private readonly Stream _source;
#pragma warning restore CA2213
    private readonly long _length;
    private readonly IProgress<long>? _progress;

    public BoxProgressStreamContent(
        Stream source,
        long length,
        string contentType,
        IProgress<long>? progress)
    {
        _source = source;
        _length = length;
        _progress = progress;
        Headers.ContentLength = length;
        Headers.ContentType = new MediaTypeHeaderValue(contentType);
    }

    protected override Task SerializeToStreamAsync(
        Stream stream,
        TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(
        Stream stream,
        TransportContext? context,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(StorageStreamHelper.DefaultBufferSize);
        try
        {
            long written = 0;
            while (written < _length)
            {
                var count = (int)Math.Min(buffer.Length, _length - written);
                await _source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                written += count;
                _progress?.Report(written);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }
}

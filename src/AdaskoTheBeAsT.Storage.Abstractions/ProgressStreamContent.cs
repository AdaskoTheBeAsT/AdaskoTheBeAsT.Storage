using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Streams an exact number of bytes from a caller-owned <see cref="Stream"/> while reporting upload progress.</summary>
public sealed class ProgressStreamContent : HttpContent
{
#pragma warning disable CA2213 // Borrowed stream owned by the caller.
    private readonly Stream _source;
#pragma warning restore CA2213
    private readonly long _streamLength;
    private readonly long _reportedTotalBytes;
    private readonly IProgress<long>? _progress;

    public ProgressStreamContent(
        Stream source,
        long length,
        string contentType,
        IProgress<long>? progress = null)
        : this(source, length, length, contentType, progress)
    {
    }

    public ProgressStreamContent(
        Stream source,
        long streamLength,
        long reportedTotalBytes,
        string contentType,
        IProgress<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(streamLength);
        ArgumentOutOfRangeException.ThrowIfNegative(reportedTotalBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);

        _source = source;
        _streamLength = streamLength;
        _reportedTotalBytes = reportedTotalBytes;
        _progress = progress;
        Headers.ContentLength = streamLength;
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
            while (written < _streamLength)
            {
                var count = (int)Math.Min(buffer.Length, _streamLength - written);
                await _source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                written += count;
                if (_progress is not null)
                {
                    var reported = _streamLength == _reportedTotalBytes
                        ? written
                        : Math.Clamp(
                            (long)((Int128)written * _reportedTotalBytes / _streamLength),
                            0,
                            _reportedTotalBytes);
                    _progress.Report(reported);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _streamLength;
        return true;
    }
}

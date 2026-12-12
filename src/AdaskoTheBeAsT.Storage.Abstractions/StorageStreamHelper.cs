using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Shared streaming copy, chunked write, length validation, and rollback cleanup helpers.</summary>
public static class StorageStreamHelper
{
    public const int DefaultBufferSize = 64 * 1024;

    public static void RequireSeekableLength(
        StorageWriteRequest request,
        Stream source)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanSeek
            || source.Length - source.Position != request.Length)
        {
            throw new ArgumentException(
                "Expected the entire object payload in a seekable stream matching request.Length.",
                nameof(source));
        }
    }

    public static async Task<long> CopyAsync(
        Stream source,
        Stream destination,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        try
        {
            long copied = 0;
            while (await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) is > 0
                   and var count)
            {
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                copied += count;
                progress?.Report(copied);
            }

            return copied;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public static async Task WriteChunksAsync(
        Stream source,
        long length,
        int chunkSize,
        Func<long, ArraySegment<byte>, bool, CancellationToken, Task> write,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        ArgumentNullException.ThrowIfNull(write);

        if (length == 0)
        {
            await write(0, ArraySegment<byte>.Empty, true, cancellationToken).ConfigureAwait(false);
            progress?.Report(0);
            return;
        }

        var bytes = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            for (long offset = 0; offset < length;)
            {
                var count = (int)Math.Min(chunkSize, length - offset);
                await source.ReadExactlyAsync(bytes.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                await write(
                        offset,
                        new ArraySegment<byte>(bytes, 0, count),
                        offset + count == length,
                        cancellationToken)
                    .ConfigureAwait(false);
                offset += count;
                progress?.Report(offset);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }

    public static async Task CleanupAsync(
        Func<CancellationToken, Task> cleanup,
        Exception original)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(original);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await cleanup(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            throw new AggregateException("Write failed and cleanup requires attention.", original, error);
        }
    }
}

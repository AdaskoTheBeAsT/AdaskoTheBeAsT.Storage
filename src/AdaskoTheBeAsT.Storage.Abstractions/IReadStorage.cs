using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Streams previously stored objects out of a storage backend without buffering them into memory.</summary>
public interface IReadStorage : IStorageStore
{
    Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default);

    Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default);

    async Task<StorageDownloadMetadata> DownloadToAsync(
        StorageReadRequest request,
        Stream destination,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
        {
            throw new ArgumentException("Destination stream must be writable.", nameof(destination));
        }

        var result = await OpenReadAsync(request, cancellationToken).ConfigureAwait(false);
        await using (result.ConfigureAwait(false))
        {
            var copied = await StorageStreamHelper.CopyAsync(result.Content, destination, progress, cancellationToken)
                .ConfigureAwait(false);
            return new StorageDownloadMetadata(
                result.Length,
                result.ContentType,
                result.Version,
                result.LastModified,
                result.ContentRange,
                result.SupportsRange,
                copied);
        }
    }
}

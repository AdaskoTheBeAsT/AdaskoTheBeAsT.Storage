using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Convenience overloads for <see cref="IReadStorage"/> and <see cref="IWriteStorage"/>.</summary>
public static class StorageExtensions
{
    public static Task<StorageReadResult> OpenReadAsync(
        this IReadStorage storage,
        string objectKey,
        StorageByteRange? range = null,
        string? ifMatch = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return storage.OpenReadAsync(new StorageReadRequest(objectKey, range, ifMatch), cancellationToken);
    }

    public static Task<StorageReadResult> OpenReadAsync(
        this IReadStorage storage,
        StorageWriteReceipt receipt,
        StorageByteRange? range = null,
        bool matchVersion = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(receipt);
        return storage.OpenReadAsync(
            new StorageReadRequest(receipt.Id, range, matchVersion ? receipt.Version : null)
            {
                Targets = receipt.Targets,
                MatchTargetVersion = matchVersion,
            },
            cancellationToken);
    }

    public static Task<StorageDownloadMetadata> DownloadToAsync(
        this IReadStorage storage,
        string objectKey,
        Stream destination,
        StorageByteRange? range = null,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return storage.DownloadToAsync(
            new StorageReadRequest(objectKey, range),
            destination,
            progress,
            cancellationToken);
    }

    public static Task DeleteAsync(
        this IWriteStorage storage,
        string id,
        string? version = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return storage.DeleteAsync(new StorageWriteReceipt(id, version), cancellationToken);
    }
}

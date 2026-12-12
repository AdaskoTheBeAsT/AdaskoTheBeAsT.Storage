using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Base class for storage providers implementing both <see cref="IReadStorage"/> and <see cref="IWriteStorage"/>.</summary>
public abstract class ReadWriteStorageBase
    : IReadStorage,
        IWriteStorage
{
    public abstract string StoreName { get; }

    public abstract string ProviderName { get; }

    public abstract Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default);

    public abstract Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default);

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        CancellationToken cancellationToken = default) =>
        WriteCoreAsync(request, source, progress: null, cancellationToken);

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long> progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return WriteCoreAsync(request, source, progress, cancellationToken);
    }

    public abstract Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default);

    protected abstract Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken);
}

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Writes and rolls back objects in a storage backend.</summary>
public interface IWriteStorage : IStorageStore
{
    Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        CancellationToken cancellationToken = default);

    Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long> progress,
        CancellationToken cancellationToken = default) =>
        WriteAsync(request, source, cancellationToken);

    Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default);
}

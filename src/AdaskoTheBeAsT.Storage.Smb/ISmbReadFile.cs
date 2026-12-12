using System;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Smb;

internal interface ISmbReadFile : IAsyncDisposable
{
    long Length { get; }

    DateTimeOffset? LastModified { get; }

    uint MaxReadSize { get; }

    Task<byte[]> ReadAsync(
        long offset,
        int maxBytes,
        CancellationToken token);
}

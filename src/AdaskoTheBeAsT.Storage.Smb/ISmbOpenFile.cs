using System;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Smb;

internal interface ISmbOpenFile : IAsyncDisposable
{
    uint MaxWriteSize { get; }

    Task WriteAsync(
        long offset,
        ArraySegment<byte> chunk,
        CancellationToken token);

    Task FlushAsync(CancellationToken token);

    Task RenameAsync(
        string destinationRelativePath,
        bool overwrite,
        CancellationToken token);

    Task CloseAsync(CancellationToken token);
}

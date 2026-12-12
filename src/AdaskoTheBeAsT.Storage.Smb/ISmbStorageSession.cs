using System;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Smb;

internal interface ISmbStorageSession : IAsyncDisposable
{
    Task ConnectAsync(CancellationToken token);

    Task EnsureDirectoryAsync(
        string relativePath,
        CancellationToken token);

    Task<ISmbOpenFile> CreateNewFileAsync(
        string relativePath,
        CancellationToken token);

    Task<ISmbReadFile?> OpenReadFileAsync(
        string relativePath,
        CancellationToken token);

    Task DeleteIfExistsAsync(
        string relativePath,
        CancellationToken token);
}

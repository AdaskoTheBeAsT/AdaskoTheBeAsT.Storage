using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Ftp;

internal interface IFtpStorageSession : IAsyncDisposable
{
    Task ConnectAsync(CancellationToken token);

    Task<bool> FileExistsAsync(
        string path,
        CancellationToken token);

    Task EnsureDirectoryAsync(
        string directoryPath,
        CancellationToken token);

    Task<long> GetFileSizeAsync(
        string path,
        CancellationToken token);

    Task<DateTimeOffset?> GetModifiedTimeAsync(
        string path,
        CancellationToken token);

    Task<Stream> OpenWriteAsync(
        string path,
        CancellationToken token);

    Task<Stream> OpenReadAsync(
        string path,
        long restartPosition,
        long fileSize,
        CancellationToken token);

    Task CompleteWriteAsync(CancellationToken token);

    Task<bool> RenameAsync(
        string sourcePath,
        string destinationPath,
        bool overwrite,
        CancellationToken token);

    Task DeleteIfExistsAsync(
        string path,
        CancellationToken token);
}

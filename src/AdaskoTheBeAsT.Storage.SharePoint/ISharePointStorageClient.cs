using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Streams files in a Microsoft Graph drive, such as a SharePoint document library.</summary>
public interface ISharePointStorageClient
{
    Task<SharePointItem> GetItemAsync(
        string itemId,
        CancellationToken cancellationToken = default);

#pragma warning disable CC0072 // IAsyncEnumerable<T> methods conventionally use the Async suffix.
    IAsyncEnumerable<SharePointItem> ListAsync(
        string folderId = "root",
        CancellationToken cancellationToken = default);
#pragma warning restore CC0072

    Task<SharePointDownload> OpenDownloadAsync(
        string itemId,
        CancellationToken cancellationToken = default);

    Task DownloadToAsync(
        string itemId,
        Stream destination,
        CancellationToken cancellationToken = default);

    Task<SharePointItem> UploadAsync(
        string path,
        Stream source,
        long length,
        SharePointConflictBehavior conflictBehavior = SharePointConflictBehavior.Fail,
        CancellationToken cancellationToken = default);

    async Task<SharePointItem> UploadAsync(
        string path,
        Stream source,
        long length,
        SharePointConflictBehavior conflictBehavior,
        IProgress<long> progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var item = await UploadAsync(path, source, length, conflictBehavior, cancellationToken).ConfigureAwait(false);
        progress.Report(length);
        return item;
    }

    Task DeleteAsync(
        string itemId,
        string? ifMatch = null,
        CancellationToken cancellationToken = default);
}

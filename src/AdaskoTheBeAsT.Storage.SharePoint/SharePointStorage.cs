using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>
/// SharePoint document library storage backend implementing <see cref="IReadStorage"/> and <see cref="IWriteStorage"/>.
/// Supports Graph upload sessions, preauthenticated download redirects, byte ranges, and ETag preconditions.
/// </summary>
public sealed class SharePointStorage
    : IReadStorage,
        IWriteStorage
{
    private readonly ISharePointStorageClient _client;
    private readonly string _folder;

    public SharePointStorage(
        ISharePointStorageClient client,
        SharePointStorageOptions? options = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        var resolved = options ?? new SharePointStorageOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(resolved.StoreName);
        StoreName = resolved.StoreName;
        _folder = resolved.Folder ?? string.Empty;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(SharePoint);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var itemId = ValidateItemId(objectKey);
        try
        {
            var item = await _client.GetItemAsync(itemId, cancellationToken).ConfigureAwait(false);
            return new StorageObjectMetadata(
                StoreName,
                itemId,
                Length: item.Size,
                ContentType: item.File?.MimeType,
                Version: item.ETag);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpException(ex, itemId);
        }
    }

    public Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        var itemId = ValidateItemId(request.ObjectKey);

        if (_client is SharePointStorageClient concrete)
        {
            var normalizedRequest = request with
            {
                ObjectKey = itemId,
            };
            return concrete.OpenStreamingDownloadAsync(StoreName, normalizedRequest, cancellationToken);
        }

        return OpenCustomClientReadAsync(request, itemId, cancellationToken);
    }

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

    public async Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var itemId = ValidateItemId(receipt.Id);
        try
        {
            await _client.DeleteAsync(itemId, receipt.Version, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            if (ex.StatusCode != HttpStatusCode.NotFound)
            {
                throw MapHttpException(ex, itemId);
            }
        }
    }

    private static bool ETagMatches(
        string currentETag,
        string expectedETag)
    {
        var current = currentETag.Trim();
        var expected = expectedETag.Trim();
        if (string.Equals(current, expected, StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(current.Trim('"'), expected.Trim('"'), StringComparison.Ordinal);
    }

    private async Task<StorageReadResult> OpenCustomClientReadAsync(
        StorageReadRequest request,
        string itemId,
        CancellationToken cancellationToken)
    {
        if (request.Range.HasValue)
        {
            throw new StorageException(
                StorageError.UnsupportedRange,
                "Custom ISharePointStorageClient implementations do not support byte-range downloads.",
                storeName: StoreName,
                objectKey: itemId);
        }

        var version = await VerifyCustomIfMatchAsync(request.IfMatch, itemId, cancellationToken).ConfigureAwait(false);
        try
        {
#pragma warning disable IDISP001 // Ownership transfers to StorageReadResult.
            var download = await _client.OpenDownloadAsync(itemId, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
            return new StorageReadResult(
                download.Content,
                length: download.ContentLength,
                contentType: download.ContentType,
                version: version,
                supportsRange: false,
                dispose: download.Dispose);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpException(ex, itemId);
        }
    }

    private async Task<string?> VerifyCustomIfMatchAsync(
        string? ifMatch,
        string itemId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ifMatch)
            || string.Equals(ifMatch.Trim(), "*", StringComparison.Ordinal))
        {
            return null;
        }

        SharePointItem item;
        try
        {
            item = await _client.GetItemAsync(itemId, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpException(ex, itemId);
        }

        if (string.IsNullOrWhiteSpace(item.ETag)
            || !ETagMatches(item.ETag, ifMatch))
        {
            throw new StorageException(
                StorageError.PreconditionFailed,
                "The requested SharePoint file version did not match the supplied If-Match precondition.",
                storeName: StoreName,
                objectKey: itemId);
        }

        return item.ETag;
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ArgumentNullException.ThrowIfNull(source);

        var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var path = StorageObjectKeyValidator.ApplyPrefix(_folder, key);
        var behavior = request.Overwrite ? SharePointConflictBehavior.Replace : SharePointConflictBehavior.Fail;

        try
        {
            var item = progress is null
                ? await _client.UploadAsync(path, source, request.Length, behavior, cancellationToken)
                    .ConfigureAwait(false)
                : await _client.UploadAsync(path, source, request.Length, behavior, progress, cancellationToken)
                    .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                throw new InvalidDataException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"SharePoint did not return an item ID for upload key '{key}'."));
            }

            return new StorageWriteReceipt(item.Id, item.ETag);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpException(ex, key);
        }
    }

    private string ValidateItemId(string objectKey)
    {
        var normalized = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        if (normalized.Contains('/', StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Expected a single non-relative SharePoint item ID.",
                storeName: StoreName,
                objectKey: normalized);
        }

        return normalized;
    }

    private StorageException MapHttpException(
        HttpRequestException ex,
        string objectKey)
    {
        var error = ex.StatusCode switch
        {
            HttpStatusCode.NotFound => StorageError.NotFound,
            HttpStatusCode.Conflict => StorageError.AlreadyExists,
            HttpStatusCode.PreconditionFailed => StorageError.PreconditionFailed,
            HttpStatusCode.RequestedRangeNotSatisfiable => StorageError.RangeNotSatisfiable,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StorageError.Unauthorized,
            >= HttpStatusCode.InternalServerError => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        return new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"SharePoint request failed for object '{objectKey}'."),
            storeName: StoreName,
            objectKey: objectKey,
            innerException: ex);
    }
}

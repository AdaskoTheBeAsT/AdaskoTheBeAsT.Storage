using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Azure;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;

namespace AdaskoTheBeAsT.Storage.AzureFiles;

/// <summary>
/// Azure Files SMB share storage backend implementing <see cref="IReadStorage"/> and <see cref="IWriteStorage"/>.
/// Writes stage to a temporary <c>.partial</c> file in 4 MiB ranges and atomically rename into place.
/// </summary>
public sealed class AzureFilesStorage
    : IReadStorage,
        IWriteStorage
{
    private const int ChunkSize = 4 * 1024 * 1024;
    private readonly ShareDirectoryClient _directory;
    private readonly string? _keyPrefix;

    public AzureFilesStorage(
        ShareDirectoryClient directory,
        AzureFilesStorageOptions? options = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        var resolved = options ?? new AzureFilesStorageOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(resolved.StoreName);
        StoreName = resolved.StoreName;
        _keyPrefix = resolved.KeyPrefix;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(AzureFiles);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var fullKey = StorageObjectKeyValidator.ApplyPrefix(_keyPrefix, normalizedKey);
        var fileClient = GetFileClient(fullKey);

        try
        {
            var response = await fileClient.GetPropertiesAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var props = response.Value;
            var etag = props.ETag == default ? null : props.ETag.ToString();
            var lastModified = props.LastModified == default ? (DateTimeOffset?)null : props.LastModified;
            IReadOnlyDictionary<string, string>? metadata = props.Metadata is { Count: > 0 }
                ? new Dictionary<string, string>(props.Metadata, StringComparer.Ordinal)
                : null;

            return new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: props.ContentLength,
                ContentType: props.ContentType,
                Version: etag,
                LastModified: lastModified,
                CustomMetadata: metadata);
        }
        catch (RequestFailedException ex)
        {
            throw MapRequestFailedException(ex, normalizedKey);
        }
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var fullKey = StorageObjectKeyValidator.ApplyPrefix(_keyPrefix, normalizedKey);
        var fileClient = GetFileClient(fullKey);
        var options = request.Range is { } range
            ? new ShareFileDownloadOptions
            {
                Range = new HttpRange(range.From, range.Length),
            }
            : new ShareFileDownloadOptions();

        Response<ShareFileDownloadInfo> response;
        try
        {
            response = await fileClient.DownloadAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            throw MapRequestFailedException(ex, normalizedKey);
        }

        return CreateReadResult(response, request, normalizedKey);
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
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, receipt.Id);
        var fullKey = StorageObjectKeyValidator.ApplyPrefix(_keyPrefix, normalizedKey);
        var fileClient = GetFileClient(fullKey);

        try
        {
            await fileClient.DeleteIfExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            throw MapRequestFailedException(ex, normalizedKey);
        }
    }

    private static async Task UploadRangesAsync(
        ShareFileClient temporary,
        Stream source,
        long length,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        if (length == 0)
        {
            progress?.Report(0);
            return;
        }

        await StorageStreamHelper.WriteChunksAsync(
                source,
                length,
                ChunkSize,
                async (
                    offset,
                    chunk,
                    _,
                    ct) =>
                {
                    var body = new MemoryStream(chunk.Array!, chunk.Offset, chunk.Count, writable: false);
                    await using (body.ConfigureAwait(false))
                    {
                        await temporary.UploadRangeAsync(
                                new HttpRange(offset, chunk.Count),
                                body,
                                cancellationToken: ct)
                            .ConfigureAwait(false);
                    }
                },
                progress,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static Task CleanupTemporaryAsync(
        ShareFileClient temporary,
        Exception original) =>
        StorageStreamHelper.CleanupAsync(
            async ct => await temporary.DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false),
            original);

    private static long? ResolveLength(
        StorageContentRange? contentRange,
        ShareFileDownloadInfo download,
        long? rawContentLength)
    {
        if (contentRange.HasValue)
        {
            return contentRange.Value.Length;
        }

        if (download.ContentLength > 0)
        {
            return download.ContentLength;
        }

        if (rawContentLength.HasValue)
        {
            return rawContentLength.Value;
        }

        return download.Content.CanSeek ? download.Content.Length : null;
    }

    private static bool MatchesTag(
        string actual,
        string expected) =>
        string.Equals(
            actual.Trim().Trim('"'),
            expected.Trim().TrimStart('W', '/').Trim('"'),
            StringComparison.Ordinal);

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var fullKey = StorageObjectKeyValidator.ApplyPrefix(_keyPrefix, normalizedKey);
        var (parentDirectory, leafName) = ResolveParentDirectory(fullKey);
        var temporary = parentDirectory.GetFileClient(
            string.Create(CultureInfo.InvariantCulture, $"{leafName}.{Guid.NewGuid():N}.partial"));

        await CreateTemporaryFileAsync(temporary, request, normalizedKey, cancellationToken).ConfigureAwait(false);

        try
        {
            await UploadRangesAsync(temporary, source, request.Length, progress, cancellationToken)
                .ConfigureAwait(false);
            var destination = string.IsNullOrEmpty(_directory.Path) ? fullKey : $"{_directory.Path}/{fullKey}";
            var rename = await temporary.RenameAsync(
                    destination,
                    new ShareFileRenameOptions
                    {
                        ReplaceIfExists = request.Overwrite,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            using var rawResponse = rename.GetRawResponse();
            var etag = rawResponse.Headers.ETag;
            return new StorageWriteReceipt(normalizedKey, etag.HasValue ? etag.Value.ToString("H") : null);
        }
        catch (RequestFailedException ex)
        {
            var mapped = MapRequestFailedException(ex, normalizedKey);
            await CleanupTemporaryAsync(temporary, mapped).ConfigureAwait(false);
            throw mapped;
        }
        catch (Exception error)
        {
            await CleanupTemporaryAsync(temporary, error).ConfigureAwait(false);
            throw;
        }
    }

    private async Task CreateTemporaryFileAsync(
        ShareFileClient temporary,
        StorageWriteRequest request,
        string normalizedKey,
        CancellationToken cancellationToken)
    {
        var createOptions = new ShareFileCreateOptions
        {
            HttpHeaders = new ShareFileHttpHeaders
            {
                ContentType = request.ContentType,
            },
        };
        if (request.Metadata is { Count: > 0 })
        {
            createOptions.Metadata = new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal);
        }

        try
        {
            await temporary.CreateAsync(request.Length, createOptions, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            throw MapRequestFailedException(ex, normalizedKey);
        }
    }

    private StorageReadResult CreateReadResult(
        Response<ShareFileDownloadInfo> response,
        StorageReadRequest request,
        string normalizedKey)
    {
        var download = response.Value;
        try
        {
            var details = download.Details;
            var etag = details.ETag == default ? null : details.ETag.ToString();
            ValidateIfMatch(request.IfMatch, etag, normalizedKey);

            var contentRange = request.Range.HasValue
                ? StorageRangeHelper.ParseContentRange(details.ContentRange)
                : null;
            var lastModified = details.LastModified == default ? (DateTimeOffset?)null : details.LastModified;
#pragma warning disable IDISP004 // Owned and disposed by ShareFileDownloadInfo.Dispose.
            var rawContentLength = response.GetRawResponse().Headers.ContentLength;
#pragma warning restore IDISP004
            var length = ResolveLength(contentRange, download, rawContentLength);
            var metadata = new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: contentRange?.TotalLength ?? length,
                ContentType: download.ContentType,
                Version: etag,
                LastModified: lastModified);

            return new StorageReadResult(
                download.Content,
                length: length,
                contentType: download.ContentType,
                version: etag,
                lastModified: lastModified,
                contentRange: contentRange,
                supportsRange: true,
                metadata: metadata,
                dispose: download.Dispose);
        }
        catch
        {
            download.Dispose();
            throw;
        }
    }

    private void ValidateIfMatch(
        string? ifMatch,
        string? actualEtag,
        string normalizedKey)
    {
        if (string.IsNullOrWhiteSpace(ifMatch)
            || string.Equals(ifMatch.Trim(), "*", StringComparison.Ordinal))
        {
            return;
        }

        if (actualEtag is null
            || !MatchesTag(actualEtag, ifMatch))
        {
            throw new StorageException(
                StorageError.PreconditionFailed,
                "The Azure File ETag did not match the supplied If-Match precondition.",
                storeName: StoreName,
                objectKey: normalizedKey);
        }
    }

    private ShareFileClient GetFileClient(string fullKey)
    {
        var (parentDirectory, leafName) = ResolveParentDirectory(fullKey);
        return parentDirectory.GetFileClient(leafName);
    }

    private (ShareDirectoryClient Parent, string LeafName) ResolveParentDirectory(string fullKey)
    {
        var segments = fullKey.Split('/');
        if (segments.Length == 1)
        {
            return (_directory, segments[0]);
        }

        var current = _directory;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = current.GetSubdirectoryClient(segments[i]);
        }

        return (current, segments[^1]);
    }

    private StorageException MapRequestFailedException(
        RequestFailedException ex,
        string objectKey)
    {
        var error = ex.Status switch
        {
            404 => StorageError.NotFound,
            409 => StorageError.AlreadyExists,
            412 => StorageError.PreconditionFailed,
            416 => StorageError.RangeNotSatisfiable,
            401 or 403 => StorageError.Unauthorized,
            >= 500 => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        return new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Azure Files request failed with HTTP {ex.Status} for object '{objectKey}'."),
            storeName: StoreName,
            objectKey: objectKey,
            innerException: ex);
    }
}

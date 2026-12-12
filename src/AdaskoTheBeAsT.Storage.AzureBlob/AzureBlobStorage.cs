using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace AdaskoTheBeAsT.Storage.AzureBlob;

/// <summary>
/// Azure Blob Storage backend supporting chunked block writes, byte-range + version/ETag pinned streaming reads,
/// Blob Index Tags, server-side copy, and SAS presigned uploads.
/// </summary>
public sealed class AzureBlobStorage
    : IReadStorage,
        IWriteStorage,
        IObjectTagStorage,
        IServerSideCopyStorage,
        IPresignedUploadStorage
{
    private readonly IBlobStorageClient _client;
    private readonly string? _prefix;
    private readonly bool _useBlobVersioning;
    private readonly int _chunkSizeBytes;

    public AzureBlobStorage(AzureBlobStorageOptions options)
        : this(
            ValidateOptions(options).StoreName,
            new BlobStorageClient(CreateContainerClient(options)),
            options.Prefix,
            options.UseBlobVersioning,
            options.ChunkSizeBytes)
    {
    }

    public AzureBlobStorage(
        string storeName,
        BlobContainerClient containerClient,
        string? prefix = null,
        bool useBlobVersioning = true,
        int chunkSizeBytes = AzureBlobStorageOptions.DefaultChunkSizeBytes)
        : this(
            storeName,
            new BlobStorageClient(containerClient),
            prefix,
            useBlobVersioning,
            chunkSizeBytes)
    {
    }

    public AzureBlobStorage(
        string storeName,
        IBlobStorageClient client,
        string? prefix = null,
        bool useBlobVersioning = true,
        int chunkSizeBytes = AzureBlobStorageOptions.DefaultChunkSizeBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSizeBytes);

        StoreName = storeName.Trim();
        _client = client;
        _prefix = prefix;
        _useBlobVersioning = useBlobVersioning;
        _chunkSizeBytes = chunkSizeBytes;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(AzureBlob);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var (normalizedKey, blobName) = ResolveBlobName(objectKey);
        try
        {
            var props = await _client.GetPropertiesAsync(blobName, versionId: null, cancellationToken)
                .ConfigureAwait(false);
            var version = ResolveEffectiveVersion(props.VersionId, props.ETag, _useBlobVersioning);
            var lastModified = props.LastModified == default ? (DateTimeOffset?)null : props.LastModified;
            var customMetadata = props.Metadata is { Count: > 0 }
                ? new Dictionary<string, string>(props.Metadata, StringComparer.Ordinal)
                : null;
            return new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: props.ContentLength,
                ContentType: props.ContentType,
                Version: version,
                LastModified: lastModified,
                CustomMetadata: customMetadata);
        }
        catch (RequestFailedException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var (normalizedKey, blobName) = ResolveBlobName(request.ObjectKey);
        var httpRange = request.Range is { } range ? new HttpRange(range.From, range.Length) : default;
        var (versionId, ifMatch) = SplitVersionOrETag(request.IfMatch);

        BlobDownloadStreamingResult download;
        try
        {
            download = await _client.OpenDownloadAsync(blobName, httpRange, ifMatch, versionId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }

        return BuildReadResult(request, normalizedKey, download);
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
        CancellationToken cancellationToken = default) =>
        WriteCoreAsync(request, source, progress, cancellationToken);

    public async Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var (normalizedKey, blobName) = ResolveBlobName(receipt.Id);
        var (versionId, ifMatch) = SplitVersionOrETag(receipt.Version);

        try
        {
            await _client.DeleteIfExistsAsync(blobName, ifMatch, versionId, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _ = ex;
        }
        catch (RequestFailedException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    public async Task SetTagsAsync(
        string objectKey,
        IReadOnlyDictionary<string, string> tags,
        string? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var (normalizedKey, blobName) = ResolveBlobName(objectKey);
        var (versionId, ifMatch) = SplitVersionOrETag(expectedVersion);
        var mutableTags = new Dictionary<string, string>(tags, StringComparer.Ordinal);

        try
        {
            await _client.SetTagsAsync(blobName, mutableTags, versionId, ifMatch, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetTagsAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var (normalizedKey, blobName) = ResolveBlobName(objectKey);
        try
        {
            return await _client.GetTagsAsync(blobName, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    public async Task<StorageWriteReceipt> CopyAsync(
        string sourceObjectKey,
        string destinationObjectKey,
        bool overwrite = false,
        string? expectedSourceVersion = null,
        CancellationToken cancellationToken = default)
    {
        var (_, sourceBlobName) = ResolveBlobName(sourceObjectKey);
        var (destNormalizedKey, destBlobName) = ResolveBlobName(destinationObjectKey);
        var (sourceVersionId, sourceIfMatch) = SplitVersionOrETag(expectedSourceVersion);

        try
        {
            var props = await _client
                .CopyAsync(sourceBlobName, destBlobName, overwrite, sourceVersionId, sourceIfMatch, cancellationToken)
                .ConfigureAwait(false);
            var version = ResolveEffectiveVersion(props.VersionId, props.ETag, _useBlobVersioning);
            return new StorageWriteReceipt(destNormalizedKey, version);
        }
        catch (RequestFailedException ex)
        {
            throw TranslateException(ex, destNormalizedKey, isCreateOnly: !overwrite);
        }
    }

    public Task<PresignedUploadTarget> CreatePresignedUploadAsync(
        PresignedUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        var (_, blobName) = ResolveBlobName(request.ObjectKey);
        var expiresAtUtc = DateTimeOffset.UtcNow.Add(request.ExpiresIn);
        var uri = _client.CreatePresignedUploadUri(blobName, expiresAtUtc, request.ContentType);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-ms-blob-type"] = "BlockBlob",
        };
        if (!string.IsNullOrWhiteSpace(request.ContentType))
        {
            headers["Content-Type"] = request.ContentType.Trim();
        }

        return Task.FromResult(new PresignedUploadTarget(uri, "PUT", expiresAtUtc, headers));
    }

    internal static bool LooksLikeETag(string value)
    {
        var trimmed = value.Trim();
#pragma warning disable MA0001 // StartsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        return trimmed.StartsWith('"')
#pragma warning restore MA0001
               || trimmed.StartsWith("W/\"", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ResolveEffectiveVersion(
        string? versionId,
        ETag eTag,
        bool preferVersionId)
    {
        if (preferVersionId && !string.IsNullOrWhiteSpace(versionId))
        {
            return versionId;
        }

        var rawTag = eTag.ToString();
        return !string.IsNullOrWhiteSpace(rawTag) ? rawTag : versionId;
    }

    private static AzureBlobStorageOptions ValidateOptions(AzureBlobStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.StoreName))
        {
            throw new ArgumentException("AzureBlobStorageOptions.StoreName is required.", nameof(options));
        }

        return options;
    }

    private static BlobContainerClient CreateContainerClient(AzureBlobStorageOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ContainerName))
        {
            throw new ArgumentException("AzureBlobStorageOptions.ContainerName is required.", nameof(options));
        }

        var containerName = options.ContainerName.Trim();
        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return new BlobContainerClient(options.ConnectionString.Trim(), containerName);
        }

        if (string.IsNullOrWhiteSpace(options.ServiceUri)
            || !Uri.TryCreate(options.ServiceUri.Trim(), UriKind.Absolute, out var serviceUri))
        {
            throw new ArgumentException(
                "AzureBlobStorageOptions requires either a valid ConnectionString or ServiceUri.",
                nameof(options));
        }

        var credential = AzureCredentialFactory.Create(options.Credential, options.ManagedIdentityClientId);
        return new BlobServiceClient(serviceUri, credential).GetBlobContainerClient(containerName);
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
        if (!source.CanRead)
        {
            throw new ArgumentException("Source stream must be readable.", nameof(source));
        }

        var (normalizedKey, blobName) = ResolveBlobName(request.ObjectKey);
        try
        {
            var info = await _client
                .UploadAsync(
                    blobName,
                    source,
                    request.Length,
                    request.ContentType,
                    request.Overwrite,
                    _chunkSizeBytes,
                    request.Metadata,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            var version = ResolveEffectiveVersion(info.VersionId, info.ETag, _useBlobVersioning);
            return new StorageWriteReceipt(normalizedKey, version);
        }
        catch (RequestFailedException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: !request.Overwrite);
        }
    }

    private StorageReadResult BuildReadResult(
        StorageReadRequest request,
        string normalizedKey,
        BlobDownloadStreamingResult download)
    {
        try
        {
            var details = download.Details;
            var contentRange = request.Range.HasValue
                ? StorageRangeHelper.ParseContentRange(details.ContentRange)
                : null;
            var version = ResolveEffectiveVersion(details.VersionId, details.ETag, _useBlobVersioning);
            var lastModified = details.LastModified == default ? (DateTimeOffset?)null : details.LastModified;
            var length = contentRange?.Length ?? (details.ContentLength >= 0 ? details.ContentLength : (long?)null);
            var customMetadata = details.Metadata is { Count: > 0 }
                ? new Dictionary<string, string>(details.Metadata, StringComparer.Ordinal)
                : null;

            var metadata = new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: contentRange?.TotalLength ?? length,
                ContentType: details.ContentType,
                Version: version,
                LastModified: lastModified,
                CustomMetadata: customMetadata);

            return new StorageReadResult(
                download.Content,
                length: length,
                contentType: details.ContentType,
                version: version,
                lastModified: lastModified,
                contentRange: contentRange,
                supportsRange: true,
                metadata: metadata,
                dispose: download.Dispose);
        }
        catch
        {
#pragma warning disable IDISP007
            download.Dispose();
#pragma warning restore IDISP007
            throw;
        }
    }

    private (string NormalizedKey, string BlobName) ResolveBlobName(string objectKey)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var blobName = StorageObjectKeyValidator.ApplyPrefix(_prefix, normalizedKey);
        return (normalizedKey, blobName);
    }

    private (string? VersionId, ETag? IfMatch) SplitVersionOrETag(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return (null, null);
        }

        var trimmed = version.Trim();
        if (string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return (null, null);
        }

        if (_useBlobVersioning && !LooksLikeETag(trimmed))
        {
            return (trimmed, null);
        }

        return (null, new ETag(trimmed));
    }

    private StorageException TranslateException(
        RequestFailedException ex,
        string objectKey,
        bool isCreateOnly)
    {
        var error = ex.Status switch
        {
            404 => StorageError.NotFound,
            409 => StorageError.AlreadyExists,
            412 when isCreateOnly => StorageError.AlreadyExists,
            412 => StorageError.PreconditionFailed,
            416 => StorageError.RangeNotSatisfiable,
            401 or 403 => StorageError.Unauthorized,
            408 or 429 or >= 500 => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        return new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Azure Blob Storage returned HTTP {ex.Status} ({ex.ErrorCode ?? "Unknown"}) for '{objectKey}'."),
            StoreName,
            objectKey,
            ex);
    }
}

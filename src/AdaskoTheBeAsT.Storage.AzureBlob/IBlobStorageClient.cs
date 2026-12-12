using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs.Models;

namespace AdaskoTheBeAsT.Storage.AzureBlob;

/// <summary>Abstraction over Azure Blob Storage container operations for testability and streaming I/O.</summary>
public interface IBlobStorageClient
{
#pragma warning disable S107 // Public interface contract for Azure Blob upload parameters.
    Task<BlobContentInfo> UploadAsync(
        string blobName,
        Stream source,
        long length,
        string contentType,
        bool overwrite,
        int chunkSizeBytes,
        IReadOnlyDictionary<string, string>? metadata,
        IProgress<long>? progress,
        CancellationToken cancellationToken = default);
#pragma warning restore S107

    Task<BlobDownloadStreamingResult> OpenDownloadAsync(
        string blobName,
        HttpRange range = default,
        ETag? ifMatch = null,
        string? versionId = null,
        CancellationToken cancellationToken = default);

    Task<BlobProperties> GetPropertiesAsync(
        string blobName,
        string? versionId = null,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteIfExistsAsync(
        string blobName,
        ETag? ifMatch = null,
        string? versionId = null,
        CancellationToken cancellationToken = default);

    Task SetTagsAsync(
        string blobName,
        IDictionary<string, string> tags,
        string? versionId = null,
        ETag? ifMatch = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, string>> GetTagsAsync(
        string blobName,
        CancellationToken cancellationToken = default);

    Task<BlobProperties> CopyAsync(
        string sourceBlobName,
        string destinationBlobName,
        bool overwrite,
        string? sourceVersionId = null,
        ETag? sourceIfMatch = null,
        CancellationToken cancellationToken = default);

    Uri CreatePresignedUploadUri(
        string blobName,
        DateTimeOffset expiresOn,
        string? contentType = null);
}

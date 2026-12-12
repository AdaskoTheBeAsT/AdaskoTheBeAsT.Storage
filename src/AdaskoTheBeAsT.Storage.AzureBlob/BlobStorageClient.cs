using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;

namespace AdaskoTheBeAsT.Storage.AzureBlob;

/// <summary>Default <see cref="IBlobStorageClient"/> backed by <see cref="BlobContainerClient"/>.</summary>
public sealed class BlobStorageClient : IBlobStorageClient
{
    private readonly BlobContainerClient _container;

    public BlobStorageClient(BlobContainerClient container)
    {
        _container = container ?? throw new ArgumentNullException(nameof(container));
    }

    public async Task<BlobContentInfo> UploadAsync(
        string blobName,
        Stream source,
        long length,
        string contentType,
        bool overwrite,
        int chunkSizeBytes,
        IReadOnlyDictionary<string, string>? metadata,
        IProgress<long>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blobName);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSizeBytes);

        var blockBlob = _container.GetBlockBlobClient(blobName);
        var blockIds = new List<string>();

        if (length > 0)
        {
            var blockIndex = 0;
            await StorageStreamHelper.WriteChunksAsync(
                    source,
                    length,
                    chunkSizeBytes,
                    async (
                        _,
                        chunk,
                        _,
                        ct) =>
                    {
                        var blockId = CreateBlockId(blockIndex++);
                        var chunkStream = new MemoryStream(chunk.Array!, chunk.Offset, chunk.Count, writable: false);
                        await using (chunkStream.ConfigureAwait(false))
                        {
                            await blockBlob.StageBlockAsync(blockId, chunkStream, options: null, ct)
                                .ConfigureAwait(false);
                        }

                        blockIds.Add(blockId);
                    },
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            progress?.Report(0);
        }

        var commitOptions = CreateCommitBlockListOptions(contentType, overwrite, metadata);
        var response = await blockBlob
            .CommitBlockListAsync(blockIds, commitOptions, cancellationToken)
            .ConfigureAwait(false);
        return response.Value;
    }

    public async Task<BlobDownloadStreamingResult> OpenDownloadAsync(
        string blobName,
        HttpRange range = default,
        ETag? ifMatch = null,
        string? versionId = null,
        CancellationToken cancellationToken = default)
    {
        var blob = GetBlobClient(blobName, versionId);
        var options = new BlobDownloadOptions
        {
            Range = range,
            Conditions = ifMatch.HasValue
                ? new BlobRequestConditions
                {
                    IfMatch = ifMatch.Value,
                }
                : null,
        };

        var response = await blob.DownloadStreamingAsync(options, cancellationToken).ConfigureAwait(false);
        return response.Value;
    }

    public async Task<BlobProperties> GetPropertiesAsync(
        string blobName,
        string? versionId = null,
        CancellationToken cancellationToken = default)
    {
        var blob = GetBlobClient(blobName, versionId);
        var response = await blob.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return response.Value;
    }

    public async Task<bool> DeleteIfExistsAsync(
        string blobName,
        ETag? ifMatch = null,
        string? versionId = null,
        CancellationToken cancellationToken = default)
    {
        var blob = GetBlobClient(blobName, versionId);
        var conditions = ifMatch.HasValue
            ? new BlobRequestConditions
            {
                IfMatch = ifMatch.Value,
            }
            : null;
        var response = await blob
            .DeleteIfExistsAsync(DeleteSnapshotsOption.None, conditions, cancellationToken)
            .ConfigureAwait(false);
        return response.Value;
    }

    public async Task SetTagsAsync(
        string blobName,
        IDictionary<string, string> tags,
        string? versionId = null,
        ETag? ifMatch = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var blob = GetBlobClient(blobName, versionId);
        var conditions = ifMatch.HasValue
            ? new BlobRequestConditions
            {
                IfMatch = ifMatch.Value,
            }
            : null;
        using var response = await blob
            .SetTagsAsync(tags, conditions, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetTagsAsync(
        string blobName,
        CancellationToken cancellationToken = default)
    {
        var blob = GetBlobClient(blobName, versionId: null);
        var response = await blob.GetTagsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (response.Value.Tags is { Count: > 0 })
        {
            return new Dictionary<string, string>(response.Value.Tags, StringComparer.Ordinal);
        }

        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public async Task<BlobProperties> CopyAsync(
        string sourceBlobName,
        string destinationBlobName,
        bool overwrite,
        string? sourceVersionId = null,
        ETag? sourceIfMatch = null,
        CancellationToken cancellationToken = default)
    {
        var sourceBlob = GetBlobClient(sourceBlobName, sourceVersionId);
        var destBlob = GetBlobClient(destinationBlobName, versionId: null);

        var copyOptions = new BlobCopyFromUriOptions
        {
            SourceConditions = sourceIfMatch.HasValue
                ? new BlobRequestConditions
                {
                    IfMatch = sourceIfMatch.Value,
                }
                : null,
            DestinationConditions = overwrite
                ? null
                : new BlobRequestConditions
                {
                    IfNoneMatch = ETag.All,
                },
        };

        var operation = await destBlob
            .StartCopyFromUriAsync(sourceBlob.Uri, copyOptions, cancellationToken)
            .ConfigureAwait(false);
        await operation.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false);

        var props = await destBlob.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return props.Value;
    }

    public Uri CreatePresignedUploadUri(
        string blobName,
        DateTimeOffset expiresOn,
        string? contentType = null)
    {
        var blob = GetBlobClient(blobName, versionId: null);
        if (!blob.CanGenerateSasUri)
        {
            throw new StorageException(
                StorageError.InvalidRequest,
                "The configured Azure Blob client cannot generate SAS URIs (requires shared key credentials).",
                objectKey: blobName);
        }

        var builder = new BlobSasBuilder(BlobSasPermissions.Create | BlobSasPermissions.Write, expiresOn);
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            builder.ContentType = contentType.Trim();
        }

        return blob.GenerateSasUri(builder);
    }

    private static CommitBlockListOptions CreateCommitBlockListOptions(
        string contentType,
        bool overwrite,
        IReadOnlyDictionary<string, string>? metadata) =>
        new()
        {
            HttpHeaders = new BlobHttpHeaders
            {
                ContentType = contentType,
            },
            Metadata = metadata is { Count: > 0 }
                ? new Dictionary<string, string>(metadata, StringComparer.Ordinal)
                : null,
            Conditions = overwrite
                ? null
                : new BlobRequestConditions
                {
                    IfNoneMatch = ETag.All,
                },
        };

    private static string CreateBlockId(int index)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"blk-{index:D8}");
        return Convert.ToBase64String(Encoding.ASCII.GetBytes(text));
    }

    private BlobClient GetBlobClient(
        string blobName,
        string? versionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blobName);
        var client = _container.GetBlobClient(blobName);
        return string.IsNullOrWhiteSpace(versionId) ? client : client.WithVersion(versionId.Trim());
    }
}

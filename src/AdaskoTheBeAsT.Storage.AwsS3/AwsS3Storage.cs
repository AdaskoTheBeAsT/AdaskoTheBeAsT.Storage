using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Amazon.S3;
using Amazon.S3.Model;

namespace AdaskoTheBeAsT.Storage.AwsS3;

/// <summary>
/// Amazon S3 and S3-compatible storage backend supporting single-part and multipart writes,
/// byte-range + ETag/VersionId streaming reads, object tagging, server-side copy, and presigned uploads.
/// </summary>
public sealed class AwsS3Storage
    : IReadStorage,
        IWriteStorage,
        IObjectTagStorage,
        IServerSideCopyStorage,
        IPresignedUploadStorage,
        IDisposable
{
    private readonly AmazonS3Client? _ownedClient;
    private readonly IAmazonS3 _client;
    private readonly string _bucketName;
    private readonly string? _prefix;
    private readonly bool _useObjectVersioning;
    private readonly int _partSizeBytes;
    private int _disposed;

    public AwsS3Storage(AwsS3StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.StoreName))
        {
            throw new ArgumentException("AwsS3StorageOptions.StoreName is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.BucketName))
        {
            throw new ArgumentException("AwsS3StorageOptions.BucketName is required.", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.PartSizeBytes);

        StoreName = options.StoreName.Trim();
        _bucketName = options.BucketName.Trim();
        _prefix = options.Prefix;
        _useObjectVersioning = options.UseObjectVersioning;
        _partSizeBytes = options.PartSizeBytes;
        _ownedClient = AwsS3ClientFactory.Create(options);
        _client = _ownedClient;
    }

    public AwsS3Storage(
        string storeName,
        string bucketName,
        IAmazonS3 client,
        string? prefix = null,
        bool useObjectVersioning = true,
        int partSizeBytes = AwsS3StorageOptions.DefaultPartSizeBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(partSizeBytes);

        StoreName = storeName.Trim();
        _bucketName = bucketName.Trim();
        _client = client;
        _prefix = prefix;
        _useObjectVersioning = useObjectVersioning;
        _partSizeBytes = partSizeBytes;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(AwsS3);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var (normalizedKey, s3Key) = ResolveS3Key(objectKey);

        try
        {
            var response = await _client
                .GetObjectMetadataAsync(
                    new GetObjectMetadataRequest
                    {
                        BucketName = _bucketName,
                        Key = s3Key,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            var version = ResolveEffectiveVersion(response.VersionId, response.ETag, _useObjectVersioning);
            var lastModified = ToUtcOffset(response.LastModified);
            var customMetadata = ExtractCustomMetadata(response.Metadata);
            return new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: response.ContentLength,
                ContentType: response.Headers.ContentType,
                Version: version,
                LastModified: lastModified,
                CustomMetadata: customMetadata);
        }
        catch (AmazonS3Exception ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var (normalizedKey, s3Key) = ResolveS3Key(request.ObjectKey);
        var getRequest = BuildGetObjectRequest(s3Key, request);

        GetObjectResponse response;
        try
        {
#pragma warning disable IDISP001
            response = await _client.GetObjectAsync(getRequest, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
        }
        catch (AmazonS3Exception ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }

        return BuildReadResult(request, normalizedKey, response);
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
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(receipt);
        var (normalizedKey, s3Key) = ResolveS3Key(receipt.Id);

        var deleteRequest = new DeleteObjectRequest
        {
            BucketName = _bucketName,
            Key = s3Key,
        };
        ApplyDeleteVersionCondition(deleteRequest, receipt.Version);

        try
        {
            await _client.DeleteObjectAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            _ = ex;
        }
        catch (AmazonS3Exception ex)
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
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(tags);
        var (normalizedKey, s3Key) = ResolveS3Key(objectKey);

        var tagSet = new List<Tag>(tags.Count);
        foreach (var pair in tags)
        {
            tagSet.Add(
                new Tag
                {
                    Key = pair.Key,
                    Value = pair.Value,
                });
        }

        var request = new PutObjectTaggingRequest
        {
            BucketName = _bucketName,
            Key = s3Key,
            Tagging = new Tagging
            {
                TagSet = tagSet,
            },
        };
        if (!string.IsNullOrWhiteSpace(expectedVersion)
            && _useObjectVersioning
            && !LooksLikeETag(expectedVersion))
        {
            request.VersionId = expectedVersion.Trim();
        }

        try
        {
            await _client.PutObjectTaggingAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetTagsAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var (normalizedKey, s3Key) = ResolveS3Key(objectKey);

        try
        {
            var response = await _client
                .GetObjectTaggingAsync(
                    new GetObjectTaggingRequest
                    {
                        BucketName = _bucketName,
                        Key = s3Key,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (response.Tagging is not null)
            {
                foreach (var tag in response.Tagging)
                {
                    result[tag.Key] = tag.Value;
                }
            }

            return result;
        }
        catch (AmazonS3Exception ex)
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
        ThrowIfDisposed();
        var (_, sourceS3Key) = ResolveS3Key(sourceObjectKey);
        var (destNormalizedKey, destS3Key) = ResolveS3Key(destinationObjectKey);

        if (!overwrite
            && await ObjectExistsAsync(destS3Key, destNormalizedKey, cancellationToken).ConfigureAwait(false))
        {
            throw new StorageException(
                StorageError.AlreadyExists,
                "The destination S3 object already exists and overwrite is disabled.",
                StoreName,
                destNormalizedKey);
        }

        var copyRequest = BuildCopyRequest(sourceS3Key, destS3Key, expectedSourceVersion);
        try
        {
            var response = await _client.CopyObjectAsync(copyRequest, cancellationToken).ConfigureAwait(false);
            var version = ResolveEffectiveVersion(response.VersionId, response.ETag, _useObjectVersioning);
            return new StorageWriteReceipt(destNormalizedKey, version);
        }
        catch (AmazonS3Exception ex)
        {
            throw TranslateException(ex, destNormalizedKey, isCreateOnly: !overwrite);
        }
    }

    public async Task<PresignedUploadTarget> CreatePresignedUploadAsync(
        PresignedUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        var (_, s3Key) = ResolveS3Key(request.ObjectKey);
        var expiresAtUtc = DateTimeOffset.UtcNow.Add(request.ExpiresIn);
        var presignRequest = new GetPreSignedUrlRequest
        {
            BucketName = _bucketName,
            Key = s3Key,
            Verb = HttpVerb.PUT,
            Expires = expiresAtUtc.UtcDateTime,
            ContentType = string.IsNullOrWhiteSpace(request.ContentType) ? null : request.ContentType.Trim(),
        };

        var url = await _client.GetPreSignedURLAsync(presignRequest).ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(request.ContentType))
        {
            headers["Content-Type"] = request.ContentType.Trim();
        }

        return new PresignedUploadTarget(new Uri(url, UriKind.Absolute), "PUT", expiresAtUtc, headers);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _ownedClient?.Dispose();
        }
    }

    internal static bool LooksLikeETag(string value)
    {
        var trimmed = value.Trim();
#pragma warning disable MA0001 // StartsWith/EndsWith(char) are ordinal and net10.0 has no (char, StringComparison) overloads.
        return trimmed.StartsWith('"') && trimmed.EndsWith('"');
#pragma warning restore MA0001
    }

    internal static string? ResolveEffectiveVersion(
        string? versionId,
        string? eTag,
        bool preferVersionId)
    {
        if (preferVersionId
            && !string.IsNullOrWhiteSpace(versionId)
            && !string.Equals(versionId, "null", StringComparison.OrdinalIgnoreCase))
        {
            return versionId;
        }

        return !string.IsNullOrWhiteSpace(eTag) ? eTag : versionId;
    }

    private static ByteRange? CreateByteRange(StorageByteRange? range)
    {
        if (range is not { } value)
        {
            return null;
        }

        return value.To.HasValue
            ? new ByteRange(value.From, value.To.Value)
            : new ByteRange(string.Create(CultureInfo.InvariantCulture, $"bytes={value.From}-"));
    }

    private static DateTimeOffset? ToUtcOffset(DateTime? value) =>
        value.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc))
            : null;

    private static Dictionary<string, string>? ExtractCustomMetadata(MetadataCollection? metadata)
    {
        if (metadata is null
            || metadata.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in metadata.Keys)
        {
            var cleanKey = key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase)
                ? key["x-amz-meta-".Length..]
                : key;
            result[cleanKey] = metadata[key];
        }

        return result;
    }

    private static void CopyMetadata(
        MetadataCollection target,
        IReadOnlyDictionary<string, string>? source)
    {
        if (source is null or { Count: 0 })
        {
            return;
        }

        foreach (var pair in source)
        {
            target[pair.Key] = pair.Value;
        }
    }

    private static StorageError ResolveError(
        AmazonS3Exception ex,
        bool isCreateOnly) =>
        ex switch
        {
            _ when IsNotFound(ex) => StorageError.NotFound,
            { StatusCode: HttpStatusCode.Conflict } => StorageError.AlreadyExists,
            _ when ex.StatusCode == HttpStatusCode.PreconditionFailed
                   || string.Equals(ex.ErrorCode, "PreconditionFailed", StringComparison.OrdinalIgnoreCase)
                => isCreateOnly ? StorageError.AlreadyExists : StorageError.PreconditionFailed,
            _ when ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                   || string.Equals(ex.ErrorCode, "InvalidRange", StringComparison.OrdinalIgnoreCase)
                => StorageError.RangeNotSatisfiable,
            { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => StorageError.Unauthorized,
            {
                    StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    or >= HttpStatusCode.InternalServerError,
                }
                => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

    private static bool IsNotFound(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.NotFound
        || string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)
        || string.Equals(ex.ErrorCode, "NoSuchVersion", StringComparison.OrdinalIgnoreCase)
        || string.Equals(ex.ErrorCode, "NoSuchBucket", StringComparison.OrdinalIgnoreCase);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private (string NormalizedKey, string S3Key) ResolveS3Key(string objectKey)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var s3Key = StorageObjectKeyValidator.ApplyPrefix(_prefix, normalizedKey);
        return (normalizedKey, s3Key);
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead)
        {
            throw new ArgumentException("Source stream must be readable.", nameof(source));
        }

        var (normalizedKey, s3Key) = ResolveS3Key(request.ObjectKey);
        try
        {
            return request.Length <= _partSizeBytes
                ? await PutSinglePartAsync(request, normalizedKey, s3Key, source, progress, cancellationToken)
                    .ConfigureAwait(false)
                : await PutMultipartAsync(request, normalizedKey, s3Key, source, progress, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: !request.Overwrite);
        }
    }

    private async Task<StorageWriteReceipt> PutSinglePartAsync(
        StorageWriteRequest request,
        string normalizedKey,
        string s3Key,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var putRequest = new PutObjectRequest
        {
            BucketName = _bucketName,
            Key = s3Key,
            ContentType = request.ContentType,
            IfNoneMatch = request.Overwrite ? null : "*",
            InputStream = source,
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
        };
        CopyMetadata(putRequest.Metadata, request.Metadata);

        var response = await _client.PutObjectAsync(putRequest, cancellationToken).ConfigureAwait(false);
        progress?.Report(request.Length);
        var version = ResolveEffectiveVersion(response.VersionId, response.ETag, _useObjectVersioning);
        return new StorageWriteReceipt(normalizedKey, version);
    }

    private async Task<StorageWriteReceipt> PutMultipartAsync(
        StorageWriteRequest request,
        string normalizedKey,
        string s3Key,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var initRequest = new InitiateMultipartUploadRequest
        {
            BucketName = _bucketName,
            Key = s3Key,
            ContentType = request.ContentType,
        };
        CopyMetadata(initRequest.Metadata, request.Metadata);

        var upload = await _client.InitiateMultipartUploadAsync(initRequest, cancellationToken).ConfigureAwait(false);
        try
        {
            var parts = await UploadPartsAsync(
                    s3Key,
                    upload.UploadId,
                    request.Length,
                    source,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            var completeResponse = await _client
                .CompleteMultipartUploadAsync(
                    new CompleteMultipartUploadRequest
                    {
                        BucketName = _bucketName,
                        Key = s3Key,
                        UploadId = upload.UploadId,
                        PartETags = parts,
                        IfNoneMatch = request.Overwrite ? null : "*",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            var version = ResolveEffectiveVersion(
                completeResponse.VersionId,
                completeResponse.ETag,
                _useObjectVersioning);
            return new StorageWriteReceipt(normalizedKey, version);
        }
        catch (Exception error)
        {
            await AbortMultipartSafelyAsync(s3Key, upload.UploadId, error).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<List<PartETag>> UploadPartsAsync(
        string s3Key,
        string uploadId,
        long totalLength,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var parts = new List<PartETag>();
        await StorageStreamHelper.WriteChunksAsync(
                source,
                totalLength,
                _partSizeBytes,
                async (
                    _,
                    chunk,
                    _,
                    ct) =>
                {
                    var partNumber = parts.Count + 1;
#pragma warning disable CC0022
                    var body = new MemoryStream(chunk.Array!, chunk.Offset, chunk.Count, writable: false);
#pragma warning restore CC0022
                    await using (body.ConfigureAwait(false))
                    {
                        var part = await _client
                            .UploadPartAsync(
                                new UploadPartRequest
                                {
                                    BucketName = _bucketName,
                                    Key = s3Key,
                                    UploadId = uploadId,
                                    PartNumber = partNumber,
                                    InputStream = body,
                                    PartSize = chunk.Count,
                                },
                                ct)
                            .ConfigureAwait(false);
                        parts.Add(new PartETag(partNumber, part.ETag));
                    }
                },
                progress,
                cancellationToken)
            .ConfigureAwait(false);
        return parts;
    }

    private Task AbortMultipartSafelyAsync(
        string s3Key,
        string uploadId,
        Exception original) =>
        StorageStreamHelper.CleanupAsync(
            async ct =>
            {
                try
                {
                    await _client
                        .AbortMultipartUploadAsync(
                            new AbortMultipartUploadRequest
                            {
                                BucketName = _bucketName,
                                Key = s3Key,
                                UploadId = uploadId,
                            },
                            ct)
                        .ConfigureAwait(false);
                }
                catch (AmazonS3Exception ex) when (IsNotFound(ex))
                {
                    _ = ex;
                }
            },
            original);

    private GetObjectRequest BuildGetObjectRequest(
        string s3Key,
        StorageReadRequest request)
    {
        var getRequest = new GetObjectRequest
        {
            BucketName = _bucketName,
            Key = s3Key,
            ByteRange = CreateByteRange(request.Range),
        };

        if (!string.IsNullOrWhiteSpace(request.IfMatch))
        {
            var trimmed = request.IfMatch.Trim();
            if (!string.Equals(trimmed, "*", StringComparison.Ordinal))
            {
                if (_useObjectVersioning && !LooksLikeETag(trimmed))
                {
                    getRequest.VersionId = trimmed;
                }
                else
                {
                    getRequest.EtagToMatch = trimmed;
                }
            }
        }

        return getRequest;
    }

    private StorageReadResult BuildReadResult(
        StorageReadRequest request,
        string normalizedKey,
        GetObjectResponse response)
    {
        try
        {
            if (request.Range.HasValue
                && response.HttpStatusCode != HttpStatusCode.PartialContent)
            {
                throw new StorageException(
                    StorageError.UnsupportedRange,
                    "The S3 endpoint did not return 206 Partial Content for the requested byte range.",
                    StoreName,
                    normalizedKey);
            }

            var contentRange = request.Range.HasValue
                ? StorageRangeHelper.ParseContentRange(response.ContentRange)
                : null;
            var length = contentRange?.Length ?? (response.ContentLength >= 0 ? response.ContentLength : (long?)null);
            var version = ResolveEffectiveVersion(response.VersionId, response.ETag, _useObjectVersioning);
            var lastModified = ToUtcOffset(response.LastModified);
            var customMetadata = ExtractCustomMetadata(response.Metadata);

            var metadata = new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: contentRange?.TotalLength ?? length,
                ContentType: response.Headers.ContentType,
                Version: version,
                LastModified: lastModified,
                CustomMetadata: customMetadata);

            return new StorageReadResult(
                response.ResponseStream,
                length: length,
                contentType: response.Headers.ContentType,
                version: version,
                lastModified: lastModified,
                contentRange: contentRange,
                supportsRange: true,
                metadata: metadata,
                dispose: response.Dispose);
        }
        catch
        {
#pragma warning disable IDISP007
            response.Dispose();
#pragma warning restore IDISP007
            throw;
        }
    }

    private void ApplyDeleteVersionCondition(
        DeleteObjectRequest deleteRequest,
        string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return;
        }

        var trimmed = version.Trim();
        if (_useObjectVersioning && !LooksLikeETag(trimmed))
        {
            deleteRequest.VersionId = trimmed;
        }
        else
        {
            deleteRequest.IfMatch = trimmed;
        }
    }

    private CopyObjectRequest BuildCopyRequest(
        string sourceS3Key,
        string destS3Key,
        string? expectedSourceVersion)
    {
        var copyRequest = new CopyObjectRequest
        {
            SourceBucket = _bucketName,
            SourceKey = sourceS3Key,
            DestinationBucket = _bucketName,
            DestinationKey = destS3Key,
        };

        if (!string.IsNullOrWhiteSpace(expectedSourceVersion))
        {
            var trimmed = expectedSourceVersion.Trim();
            if (_useObjectVersioning && !LooksLikeETag(trimmed))
            {
                copyRequest.SourceVersionId = trimmed;
            }
            else
            {
                copyRequest.ETagToMatch = trimmed;
            }
        }

        return copyRequest;
    }

    private async Task<bool> ObjectExistsAsync(
        string s3Key,
        string normalizedKey,
        CancellationToken cancellationToken)
    {
        try
        {
            await _client
                .GetObjectMetadataAsync(
                    new GetObjectMetadataRequest
                    {
                        BucketName = _bucketName,
                        Key = s3Key,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return false;
        }
        catch (AmazonS3Exception ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    private StorageException TranslateException(
        AmazonS3Exception ex,
        string objectKey,
        bool isCreateOnly) =>
        new(
            ResolveError(ex, isCreateOnly),
            string.Create(
                CultureInfo.InvariantCulture,
                $"Amazon S3 returned HTTP {(int)ex.StatusCode} ({ex.ErrorCode ?? "Unknown"}) for '{objectKey}'."),
            StoreName,
            objectKey,
            ex);
}

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Google;
using Google.Cloud.Storage.V1;
using GcsObject = Google.Apis.Storage.v1.Data.Object;

namespace AdaskoTheBeAsT.Storage.GoogleCloud;

/// <summary>
/// Google Cloud Storage backend supporting backpressure-bounded <see cref="Pipe"/> streaming reads,
/// generation-pinned byte ranges, create-only uploads, conditional rollback deletes, custom metadata tags,
/// and server-side copy.
/// </summary>
public sealed class GoogleCloudStorage
    : IReadStorage,
        IWriteStorage,
        IObjectTagStorage,
        IServerSideCopyStorage,
        IDisposable
{
    private const int PauseWriterThreshold = 256 * 1024;
    private const int ResumeWriterThreshold = 128 * 1024;

    private readonly IGcsStorageClient? _ownedClient;
    private readonly IGcsStorageClient _client;
    private readonly string _bucketName;
    private readonly string? _prefix;
    private readonly int _chunkSizeBytes;
    private int _disposed;

    public GoogleCloudStorage(GoogleCloudStorageOptions options)
    {
        var validated = ValidateOptions(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(validated.ChunkSizeBytes);

        StoreName = validated.StoreName.Trim();
        _bucketName = validated.BucketName.Trim();
        _prefix = validated.Prefix;
        _chunkSizeBytes = validated.ChunkSizeBytes;
        _ownedClient = GcsStorageClient.CreateFromOptions(validated);
        _client = _ownedClient;
    }

    public GoogleCloudStorage(
        string storeName,
        string bucketName,
        StorageClient client,
        string? prefix = null,
        int chunkSizeBytes = GoogleCloudStorageOptions.DefaultChunkSizeBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSizeBytes);

        StoreName = storeName.Trim();
        _bucketName = bucketName.Trim();
        _prefix = prefix;
        _chunkSizeBytes = chunkSizeBytes;
        _ownedClient = new GcsStorageClient(client);
        _client = _ownedClient;
    }

    public GoogleCloudStorage(
        string storeName,
        string bucketName,
        IGcsStorageClient client,
        string? prefix = null,
        int chunkSizeBytes = GoogleCloudStorageOptions.DefaultChunkSizeBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSizeBytes);

        StoreName = storeName.Trim();
        _bucketName = bucketName.Trim();
        _prefix = prefix;
        _chunkSizeBytes = chunkSizeBytes;
        _client = client;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(GoogleCloud);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var (normalizedKey, objectName) = ResolveObjectName(objectKey);

        try
        {
            var obj = await _client.GetObjectAsync(_bucketName, objectName, options: null, cancellationToken)
                .ConfigureAwait(false);
            return ToStorageMetadata(normalizedKey, obj);
        }
        catch (GoogleApiException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership of CancellationTokenSource and Pipe stream transfers to StorageReadResult.")]
    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var (normalizedKey, objectName) = ResolveObjectName(request.ObjectKey);
        var expectedGeneration = ParseGenerationPrecondition(normalizedKey, request.IfMatch);
        var gcsObj = await FetchObjectMetadataAsync(normalizedKey, objectName, expectedGeneration, cancellationToken)
            .ConfigureAwait(false);

        var totalLength = checked((long)(gcsObj.Size ?? 0UL));
        StorageContentRange? contentRange = request.Range is { } range
            ? StorageRangeHelper.ResolveRange(totalLength, range, StoreName, normalizedKey)
            : null;

        return StartPipeDownload(normalizedKey, objectName, gcsObj, totalLength, contentRange);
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
        var (normalizedKey, objectName) = ResolveObjectName(receipt.Id);

        DeleteObjectOptions? options = null;
        if (!string.IsNullOrWhiteSpace(receipt.Version))
        {
            var generation = ParseGenerationPrecondition(normalizedKey, receipt.Version);
            if (generation.HasValue)
            {
                options = new DeleteObjectOptions
                {
                    IfGenerationMatch = generation.Value,
                };
            }
        }

        try
        {
            await _client.DeleteObjectAsync(_bucketName, objectName, options, cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            _ = ex;
        }
        catch (GoogleApiException ex)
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
        var (normalizedKey, objectName) = ResolveObjectName(objectKey);
        var expectedGeneration = ParseGenerationPrecondition(normalizedKey, expectedVersion);

        var patch = new GcsObject
        {
            Bucket = _bucketName,
            Name = objectName,
            Metadata = new Dictionary<string, string>(tags, StringComparer.Ordinal),
        };
        var patchOptions = expectedGeneration.HasValue
            ? new PatchObjectOptions
            {
                IfGenerationMatch = expectedGeneration.Value,
            }
            : null;

        try
        {
            await _client.PatchObjectAsync(patch, patchOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleApiException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetTagsAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var (normalizedKey, objectName) = ResolveObjectName(objectKey);

        try
        {
            var obj = await _client.GetObjectAsync(_bucketName, objectName, options: null, cancellationToken)
                .ConfigureAwait(false);
            if (obj.Metadata is { Count: > 0 })
            {
                return new Dictionary<string, string>(obj.Metadata, StringComparer.Ordinal);
            }

            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (GoogleApiException ex)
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
        var (sourceKey, sourceName) = ResolveObjectName(sourceObjectKey);
        var (destKey, destName) = ResolveObjectName(destinationObjectKey);
        var expectedSourceGen = ParseGenerationPrecondition(sourceKey, expectedSourceVersion);

        var copyOptions = new CopyObjectOptions
        {
            IfGenerationMatch = overwrite ? null : 0,
            IfSourceGenerationMatch = expectedSourceGen,
        };

        try
        {
            var copied = await _client
                .CopyObjectAsync(_bucketName, sourceName, _bucketName, destName, copyOptions, cancellationToken)
                .ConfigureAwait(false);
            var version = copied.Generation?.ToString(CultureInfo.InvariantCulture);
            return new StorageWriteReceipt(destKey, version);
        }
        catch (GoogleApiException ex)
        {
            throw TranslateException(ex, destKey, isCreateOnly: !overwrite);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _ownedClient?.Dispose();
        }
    }

    private static GoogleCloudStorageOptions ValidateOptions(GoogleCloudStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.StoreName))
        {
            throw new ArgumentException("GoogleCloudStorageOptions.StoreName is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.BucketName))
        {
            throw new ArgumentException("GoogleCloudStorageOptions.BucketName is required.", nameof(options));
        }

        return options;
    }

    private static DateTimeOffset? ParseUpdatedTimestamp(GcsObject obj)
    {
        if (!string.IsNullOrWhiteSpace(obj.UpdatedRaw)
            && DateTimeOffset.TryParse(
                obj.UpdatedRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return parsed;
        }

        return obj.UpdatedDateTimeOffset;
    }

    private static async Task DisposePipeAsync(
        CancellationTokenSource pumpCts,
        Task pumpTask)
    {
        try
        {
            await pumpCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
#pragma warning disable VSTHRD003
            await pumpTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException ex)
        {
            _ = ex;
        }
        finally
        {
#pragma warning disable IDISP007
            pumpCts.Dispose();
#pragma warning restore IDISP007
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private (string NormalizedKey, string ObjectName) ResolveObjectName(string objectKey)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var objectName = StorageObjectKeyValidator.ApplyPrefix(_prefix, normalizedKey);
        return (normalizedKey, objectName);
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

        var (normalizedKey, objectName) = ResolveObjectName(request.ObjectKey);
        var options = new UploadObjectOptions
        {
            IfGenerationMatch = request.Overwrite ? null : 0,
            ChunkSize = _chunkSizeBytes,
        };

        try
        {
            var result = await _client
                .UploadObjectAsync(
                    _bucketName,
                    objectName,
                    request.ContentType,
                    source,
                    request.Metadata,
                    options,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            var version = result.Generation?.ToString(CultureInfo.InvariantCulture);
            return new StorageWriteReceipt(normalizedKey, version);
        }
        catch (GoogleApiException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: !request.Overwrite);
        }
    }

    private async Task<GcsObject> FetchObjectMetadataAsync(
        string normalizedKey,
        string objectName,
        long? expectedGeneration,
        CancellationToken cancellationToken)
    {
        try
        {
            var getOptions = expectedGeneration.HasValue
                ? new GetObjectOptions
                {
                    IfGenerationMatch = expectedGeneration.Value,
                }
                : null;
            var obj = await _client.GetObjectAsync(_bucketName, objectName, getOptions, cancellationToken)
                .ConfigureAwait(false);
            if (expectedGeneration.HasValue
                && obj.Generation != expectedGeneration.Value)
            {
                throw new StorageException(
                    StorageError.PreconditionFailed,
                    "The GCS object generation did not match the supplied If-Match precondition.",
                    StoreName,
                    normalizedKey);
            }

            return obj;
        }
        catch (GoogleApiException ex)
        {
            throw TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership of pumpCts and Pipe stream transfers to StorageReadResult.")]
    private StorageReadResult StartPipeDownload(
        string normalizedKey,
        string objectName,
        GcsObject gcsObj,
        long totalLength,
        StorageContentRange? contentRange)
    {
        var generation = gcsObj.Generation;
        var metadata = ToStorageMetadata(normalizedKey, gcsObj);
        var downloadOptions = new DownloadObjectOptions
        {
            IfGenerationMatch = generation,
            Range = contentRange is { } cr ? new RangeHeaderValue(cr.From, cr.To) : null,
            DownloadValidationMode = contentRange.HasValue
                ? DownloadValidationMode.Never
                : DownloadValidationMode.Automatic,
        };

        var pipe = new Pipe(
            new PipeOptions(
                pauseWriterThreshold: PauseWriterThreshold,
                resumeWriterThreshold: ResumeWriterThreshold,
                useSynchronizationContext: false));
#pragma warning disable IDISP001
        var pumpCts = new CancellationTokenSource();
#pragma warning restore IDISP001
        var pumpTask = PumpObjectAsync(normalizedKey, objectName, downloadOptions, pipe.Writer, pumpCts.Token);
#pragma warning disable IDISP001
        var readStream = pipe.Reader.AsStream(leaveOpen: false);
#pragma warning restore IDISP001

        return new StorageReadResult(
            readStream,
            length: contentRange?.Length ?? totalLength,
            contentType: gcsObj.ContentType,
            version: metadata.Version,
            lastModified: metadata.LastModified,
            contentRange: contentRange,
            supportsRange: true,
            metadata: metadata,
            disposeAsync: () => new ValueTask(DisposePipeAsync(pumpCts, pumpTask)));
    }

    private async Task PumpObjectAsync(
        string normalizedKey,
        string objectName,
        DownloadObjectOptions options,
        PipeWriter writer,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            var destination = writer.AsStream(leaveOpen: true);
            await using (destination.ConfigureAwait(false))
            {
                await _client.DownloadObjectAsync(_bucketName, objectName, destination, options, cancellationToken)
                    .ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (GoogleApiException ex)
        {
            failure = TranslateException(ex, normalizedKey, isCreateOnly: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            failure = null;
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            await writer.CompleteAsync(failure).ConfigureAwait(false);
        }
    }

    private StorageObjectMetadata ToStorageMetadata(
        string normalizedKey,
        GcsObject obj)
    {
        var length = obj.Size.HasValue ? checked((long)obj.Size.Value) : (long?)null;
        var version = obj.Generation?.ToString(CultureInfo.InvariantCulture);
        var lastModified = ParseUpdatedTimestamp(obj);
        var customMetadata = obj.Metadata is { Count: > 0 }
            ? new Dictionary<string, string>(obj.Metadata, StringComparer.Ordinal)
            : null;
        return new StorageObjectMetadata(
            StoreName,
            normalizedKey,
            Length: length,
            ContentType: obj.ContentType,
            Version: version,
            LastModified: lastModified,
            CustomMetadata: customMetadata);
    }

    private long? ParseGenerationPrecondition(
        string normalizedKey,
        string? ifMatch)
    {
        if (string.IsNullOrWhiteSpace(ifMatch))
        {
            return null;
        }

        var trimmed = ifMatch.Trim();
        if (string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return null;
        }

        var unquoted = trimmed.Trim('"');
        if (!long.TryParse(unquoted, NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            || generation <= 0)
        {
            throw new StorageException(
                StorageError.PreconditionFailed,
                "The supplied version/If-Match value is not a valid Google Cloud Storage generation.",
                StoreName,
                normalizedKey);
        }

        return generation;
    }

    private StorageException TranslateException(
        GoogleApiException ex,
        string objectKey,
        bool isCreateOnly)
    {
        var error = ex.HttpStatusCode switch
        {
            HttpStatusCode.NotFound => StorageError.NotFound,
            HttpStatusCode.Conflict => StorageError.AlreadyExists,
            HttpStatusCode.PreconditionFailed when isCreateOnly => StorageError.AlreadyExists,
            HttpStatusCode.PreconditionFailed => StorageError.PreconditionFailed,
            HttpStatusCode.RequestedRangeNotSatisfiable => StorageError.RangeNotSatisfiable,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StorageError.Unauthorized,
            HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError =>
                StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        return new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Google Cloud Storage returned HTTP {(int)ex.HttpStatusCode} for '{objectKey}'."),
            StoreName,
            objectKey,
            ex);
    }
}

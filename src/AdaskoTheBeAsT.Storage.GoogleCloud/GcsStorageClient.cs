using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Upload;
using Google.Cloud.Storage.V1;
using GcsObject = Google.Apis.Storage.v1.Data.Object;

namespace AdaskoTheBeAsT.Storage.GoogleCloud;

/// <summary>Default <see cref="IGcsStorageClient"/> backed by <see cref="StorageClient"/>.</summary>
public sealed class GcsStorageClient : IGcsStorageClient
{
    private readonly StorageClient? _ownedClient;
    private readonly StorageClient _client;
    private int _disposed;

    public GcsStorageClient(StorageClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    private GcsStorageClient(
        StorageClient ownedClient,
        bool isOwned)
    {
        _client = ownedClient ?? throw new ArgumentNullException(nameof(ownedClient));
        _ownedClient = isOwned ? ownedClient : null;
    }

    public static GcsStorageClient CreateFromOptions(GoogleCloudStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.EndpointUri)
            && !options.UseUnauthenticatedAccess
            && string.IsNullOrWhiteSpace(options.CredentialsPath))
        {
            return new GcsStorageClient(StorageClient.Create(), isOwned: true);
        }

        var builder = new StorageClientBuilder
        {
            UnauthenticatedAccess = options.UseUnauthenticatedAccess,
        };
        if (!string.IsNullOrWhiteSpace(options.EndpointUri))
        {
            builder.BaseUri = options.EndpointUri.Trim();
        }

        if (!string.IsNullOrWhiteSpace(options.CredentialsPath))
        {
#pragma warning disable CS0618
            builder.CredentialsPath = options.CredentialsPath.Trim();
#pragma warning restore CS0618
        }

        return new GcsStorageClient(builder.Build(), isOwned: true);
    }

    public Task<GcsObject> UploadObjectAsync(
        string bucket,
        string objectName,
        string contentType,
        Stream source,
        IReadOnlyDictionary<string, string>? metadata,
        UploadObjectOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var uploadProgress = progress is null ? null : new UploadProgressAdapter(progress);
        if (metadata is { Count: > 0 })
        {
            var destination = new GcsObject
            {
                Bucket = bucket,
                Name = objectName,
                ContentType = contentType,
                Metadata = new Dictionary<string, string>(metadata, StringComparer.Ordinal),
            };
            return _client.UploadObjectAsync(destination, source, options, cancellationToken, uploadProgress);
        }

        return _client.UploadObjectAsync(
            bucket,
            objectName,
            contentType,
            source,
            options,
            cancellationToken,
            uploadProgress);
    }

    public Task<GcsObject> GetObjectAsync(
        string bucket,
        string objectName,
        GetObjectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _client.GetObjectAsync(bucket, objectName, options, cancellationToken);
    }

    public Task DownloadObjectAsync(
        string bucket,
        string objectName,
        Stream destination,
        DownloadObjectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _client.DownloadObjectAsync(bucket, objectName, destination, options, cancellationToken);
    }

    public Task DeleteObjectAsync(
        string bucket,
        string objectName,
        DeleteObjectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _client.DeleteObjectAsync(bucket, objectName, options, cancellationToken);
    }

    public Task<GcsObject> PatchObjectAsync(
        GcsObject obj,
        PatchObjectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _client.PatchObjectAsync(obj, options, cancellationToken);
    }

    public Task<GcsObject> CopyObjectAsync(
        string sourceBucket,
        string sourceObjectName,
        string destinationBucket,
        string destinationObjectName,
        CopyObjectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _client.CopyObjectAsync(
            sourceBucket,
            sourceObjectName,
            destinationBucket,
            destinationObjectName,
            options,
            cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
#pragma warning disable IDISP007
            _ownedClient?.Dispose();
#pragma warning restore IDISP007
        }
    }

    private sealed class UploadProgressAdapter(IProgress<long> progress) : IProgress<IUploadProgress>
    {
        public void Report(IUploadProgress value) => progress.Report(value.BytesSent);
    }
}

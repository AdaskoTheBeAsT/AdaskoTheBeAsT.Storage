using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Google.Cloud.Storage.V1;
using GcsObject = Google.Apis.Storage.v1.Data.Object;

namespace AdaskoTheBeAsT.Storage.GoogleCloud;

/// <summary>Abstraction over Google Cloud Storage operations for testability and streaming I/O.</summary>
public interface IGcsStorageClient : IDisposable
{
#pragma warning disable S107 // Public interface contract for Google Cloud Storage upload parameters.
    Task<GcsObject> UploadObjectAsync(
        string bucket,
        string objectName,
        string contentType,
        Stream source,
        IReadOnlyDictionary<string, string>? metadata,
        UploadObjectOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken = default);
#pragma warning restore S107

    Task<GcsObject> GetObjectAsync(
        string bucket,
        string objectName,
        GetObjectOptions? options = null,
        CancellationToken cancellationToken = default);

    Task DownloadObjectAsync(
        string bucket,
        string objectName,
        Stream destination,
        DownloadObjectOptions? options = null,
        CancellationToken cancellationToken = default);

    Task DeleteObjectAsync(
        string bucket,
        string objectName,
        DeleteObjectOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<GcsObject> PatchObjectAsync(
        GcsObject obj,
        PatchObjectOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<GcsObject> CopyObjectAsync(
        string sourceBucket,
        string sourceObjectName,
        string destinationBucket,
        string destinationObjectName,
        CopyObjectOptions? options = null,
        CancellationToken cancellationToken = default);
}

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Provider-agnostic representation of a cloud storage object creation / finalization notification.
/// </summary>
public sealed record StorageObjectEvent
{
    /// <summary>
    /// Gets the cloud storage provider that emitted the notification.
    /// </summary>
    public required StorageEventProvider Provider { get; init; }

    /// <summary>
    /// Gets the resolved allowlisted named store identifier corresponding to <see cref="ContainerOrBucketName"/>.
    /// </summary>
    public required string StoreName { get; init; }

    /// <summary>
    /// Gets the source container (Azure) or bucket (AWS S3 / GCS) reported by the notification.
    /// </summary>
    public required string ContainerOrBucketName { get; init; }

    /// <summary>
    /// Gets the decoded object key within the store.
    /// </summary>
    public required string ObjectKey { get; init; }

    /// <summary>
    /// Gets the optional provider event identifier or sequencer suitable for correlation / idempotency.
    /// </summary>
    public string? EventId { get; init; }

    /// <summary>
    /// Gets the optional version identifier (Azure <c>versionId</c>/<c>eTag</c>, S3 <c>versionId</c>/<c>eTag</c>,
    /// or GCS <c>generation</c>) for TOCTOU version pinning.
    /// </summary>
    public string? VersionId { get; init; }

    /// <summary>
    /// Gets the optional object size in bytes reported by the notification.
    /// </summary>
    public long? ContentLength { get; init; }
}

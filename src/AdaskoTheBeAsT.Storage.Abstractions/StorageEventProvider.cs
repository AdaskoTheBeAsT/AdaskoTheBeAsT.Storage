namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Identifies the cloud storage provider that emitted a normalized <see cref="StorageObjectEvent"/>.
/// </summary>
public enum StorageEventProvider
{
    /// <summary>
    /// Azure Blob Storage Event Grid (<c>Microsoft.Storage.BlobCreated</c>) notification.
    /// </summary>
    AzureBlob = 0,

    /// <summary>
    /// Amazon S3 Event Notification (<c>Records[].s3</c>) or EventBridge S3 (<c>Object Created</c>) notification.
    /// </summary>
    AwsS3 = 1,

    /// <summary>
    /// Google Cloud Storage Pub/Sub (<c>OBJECT_FINALIZE</c>) notification.
    /// </summary>
    GoogleCloudStorage = 2,
}

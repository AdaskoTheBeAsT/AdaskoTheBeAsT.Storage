namespace AdaskoTheBeAsT.Storage.GoogleCloud;

/// <summary>Configuration options for <see cref="GoogleCloudStorage"/>.</summary>
public sealed class GoogleCloudStorageOptions
{
    public const int DefaultChunkSizeBytes = 4 * 1024 * 1024;

    public string StoreName { get; set; } = string.Empty;

    public string BucketName { get; set; } = string.Empty;

    public string? Prefix { get; set; }

    public string? EndpointUri { get; set; }

    public bool UseUnauthenticatedAccess { get; set; }

    public string? CredentialsPath { get; set; }

    public int ChunkSizeBytes { get; set; } = DefaultChunkSizeBytes;
}

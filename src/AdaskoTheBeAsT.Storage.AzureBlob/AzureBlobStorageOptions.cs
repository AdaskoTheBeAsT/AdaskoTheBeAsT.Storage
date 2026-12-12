using Azure.Core;

namespace AdaskoTheBeAsT.Storage.AzureBlob;

/// <summary>Configuration options for <see cref="AzureBlobStorage"/>.</summary>
public sealed class AzureBlobStorageOptions
{
    public const int DefaultChunkSizeBytes = 4 * 1024 * 1024;

    public string StoreName { get; set; } = string.Empty;

    public string? ConnectionString { get; set; }

    public string? ServiceUri { get; set; }

    public string ContainerName { get; set; } = string.Empty;

    public string? Prefix { get; set; }

    public string? ManagedIdentityClientId { get; set; }

    public TokenCredential? Credential { get; set; }

    public bool UseBlobVersioning { get; set; } = true;

    public int ChunkSizeBytes { get; set; } = DefaultChunkSizeBytes;
}

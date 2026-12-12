namespace AdaskoTheBeAsT.Storage.AwsS3;

/// <summary>Configuration options for <see cref="AwsS3Storage"/>.</summary>
public sealed class AwsS3StorageOptions
{
    public const int DefaultPartSizeBytes = 8 * 1024 * 1024;

    public string StoreName { get; set; } = string.Empty;

    public string BucketName { get; set; } = string.Empty;

    public string? Prefix { get; set; }

    public string? Region { get; set; }

    public string? ServiceUrl { get; set; }

    public bool ForcePathStyle { get; set; }

    public string? AccessKeyId { get; set; }

    public string? SecretAccessKey { get; set; }

    public string? SessionToken { get; set; }

    public bool UseObjectVersioning { get; set; } = true;

    public int PartSizeBytes { get; set; } = DefaultPartSizeBytes;
}

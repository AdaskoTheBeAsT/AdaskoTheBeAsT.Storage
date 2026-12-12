using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.FileSystem;

/// <summary>Configuration options for <see cref="FileSystemStorage"/>.</summary>
public sealed class FileSystemStorageOptions
{
    public string StoreName { get; set; } = string.Empty;

    public string RootDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Enables <see cref="ILocalFileStorage.TryResolveTrustedLocalPath"/>. Keep <see langword="false"/> for SMB/NFS
    /// or untrusted network mounts; enable only for trusted node-local volumes.
    /// </summary>
    public bool AllowDirectLocalPath { get; set; }

    /// <summary>
    /// Computes lowercase hex SHA-256 digests during metadata reads. Disabled by default to avoid reading payloads twice.
    /// </summary>
    public bool ComputeSha256Metadata { get; set; }

    public int MaxObjectKeyLength { get; set; } = StorageObjectKeyValidator.DefaultMaxKeyLength;

    public bool CreateDirectoriesOnWrite { get; set; } = true;
}

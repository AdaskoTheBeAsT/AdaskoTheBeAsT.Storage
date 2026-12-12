using Renci.SshNet;

namespace AdaskoTheBeAsT.Storage.Sftp;

/// <summary>Configures an SFTP storage backend with pinned SHA-256 host-key verification.</summary>
public sealed class SftpStorageOptions
{
    /// <summary>Gets or sets the logical store name registered with <c>IStorageStoreResolver</c> (defaults to <c>"sftp"</c>).</summary>
    public string StoreName { get; set; } = "sftp";

    /// <summary>Gets or sets the SSH.NET connection information.</summary>
    public required ConnectionInfo Connection { get; set; }

    /// <summary>Gets or sets the existing private absolute SFTP directory (e.g. <c>"/incoming"</c>).</summary>
    public required string Directory { get; set; }

    /// <summary>Gets or sets the pinned server SHA-256 host-key fingerprint (Base64 with optional <c>SHA256:</c> prefix).</summary>
    public required string HostKeySha256 { get; set; }
}

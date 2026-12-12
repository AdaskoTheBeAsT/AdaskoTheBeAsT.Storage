using System;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using FluentFTP;

namespace AdaskoTheBeAsT.Storage.Ftp;

/// <summary>Configures an FTPS (TLS-enabled by default) or opt-in FTP storage backend.</summary>
public sealed class FtpStorageOptions
{
    /// <summary>Gets or sets the logical store name registered with <c>IStorageStoreResolver</c> (defaults to <c>"ftp"</c>).</summary>
    public string StoreName { get; set; } = "ftp";

    /// <summary>Gets or sets the remote FTP/FTPS server hostname or IP address.</summary>
    public required string Host { get; init; }

    /// <summary>Gets or sets the remote server control port (defaults to 21).</summary>
    public int Port { get; init; } = 21;

    /// <summary>Gets or sets the FTP account username.</summary>
    public required string Username { get; init; }

    /// <summary>Gets or sets the FTP account password.</summary>
    public required string Password { get; init; }

    /// <summary>Gets or sets the existing private absolute remote directory (e.g. <c>/incoming</c>).</summary>
    public required string Directory { get; init; }

    /// <summary>Gets or sets the TLS encryption mode (defaults to <see cref="FtpEncryptionMode.Explicit"/> FTPS).</summary>
    public FtpEncryptionMode EncryptionMode { get; init; } = FtpEncryptionMode.Explicit;

    /// <summary>
    /// Gets or sets whether plaintext FTP (<see cref="FtpEncryptionMode.None"/>) is permitted.
    /// Disabled by default so TLS is enforced unless explicitly opted in.
    /// </summary>
    public bool AllowInsecurePlaintext { get; init; }

    /// <summary>
    /// Gets or sets an optional server certificate SHA-256 fingerprint (Base64 or hex, with optional <c>SHA256:</c> prefix)
    /// for certificate pinning.
    /// </summary>
    public string? CertificateSha256 { get; init; }

    /// <summary>
    /// Gets or sets an optional custom server certificate validation callback when not using <see cref="CertificateSha256"/>.
    /// When omitted, standard OS PKI validation (<see cref="SslPolicyErrors.None"/>) is enforced.
    /// </summary>
    public Func<X509Certificate?, X509Chain?, SslPolicyErrors, bool>? ValidateCertificate { get; init; }

    /// <summary>Gets or sets the FTP data connection mode (defaults to <see cref="FtpDataConnectionType.AutoPassive"/>).</summary>
    public FtpDataConnectionType DataConnectionType { get; init; } = FtpDataConnectionType.AutoPassive;

    /// <summary>Gets or sets the control-channel connect timeout.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the data-channel connect timeout.</summary>
    public TimeSpan DataConnectionTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets the socket read timeout.</summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(60);
}

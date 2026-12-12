using System;

namespace AdaskoTheBeAsT.Storage.Smb;

/// <summary>Configures a direct SMB2/SMB3 share storage target.</summary>
public sealed class SmbStorageOptions
{
    /// <summary>Gets or sets the logical store name registered in DI (defaults to <c>smb</c>).</summary>
    public string StoreName { get; init; } = "smb";

    /// <summary>Gets or sets the SMB server hostname or IP address.</summary>
    public required string Host { get; init; }

    /// <summary>Gets or sets the direct TCP SMB port (defaults to 445).</summary>
    public int Port { get; init; } = 445;

    /// <summary>Gets or sets the target SMB share name (for example, <c>uploads</c>).</summary>
    public required string ShareName { get; init; }

    /// <summary>Gets or sets an optional subdirectory path inside the SMB share.</summary>
    public string Directory { get; init; } = string.Empty;

    /// <summary>Gets or sets the optional Windows/AD domain or workgroup name.</summary>
    public string Domain { get; init; } = string.Empty;

    /// <summary>Gets or sets the SMB account username.</summary>
    public required string Username { get; init; }

    /// <summary>Gets or sets the SMB account password.</summary>
    public required string Password { get; init; }

    /// <summary>Gets or sets whether SMB 3.1.1 dialect negotiation is enabled (defaults to <see langword="true"/>).</summary>
    public bool EnableSmb311 { get; init; } = true;

    /// <summary>Gets or sets whether missing <see cref="Directory"/> segments are created before writing.</summary>
    public bool EnsureDirectoryExists { get; init; }

    /// <summary>Gets or sets the maximum write/read chunk size in bytes (clamped to the server's negotiated max size).</summary>
    public int MaxWriteChunkBytes { get; init; } = 64 * 1024;

    /// <summary>Gets or sets the SMB2 protocol response timeout.</summary>
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

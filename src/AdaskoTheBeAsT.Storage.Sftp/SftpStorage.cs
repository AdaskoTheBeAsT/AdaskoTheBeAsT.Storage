using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace AdaskoTheBeAsT.Storage.Sftp;

/// <summary>
/// Unified SFTP <see cref="IReadStorage"/> and <see cref="IWriteStorage"/> implementation with pinned SHA-256 host-key
/// verification, atomic partial-file upload/rename, byte-range streaming reads, and idempotent deletes.
/// </summary>
public sealed class SftpStorage
    : IReadStorage,
        IWriteStorage
{
    private readonly ConnectionInfo _connection;
    private readonly byte[] _hostKey;
    private readonly string _directory;

    public SftpStorage(SftpStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentNullException.ThrowIfNull(options.Connection);

        StoreName = options.StoreName;
        _connection = options.Connection;
        _directory = NormalizeDirectory(options.Directory);
        _hostKey = ParseHostKey(options.HostKeySha256);
    }

    public string StoreName { get; }

    public string ProviderName => nameof(Sftp);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var path = BuildRemotePath(normalizedKey);

        using var client = CreateClient();
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            var attributes = await client.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
            return BuildMetadata(normalizedKey, attributes);
        }
        catch (Exception ex) when (ex is not StorageException and not OperationCanceledException)
        {
            throw MapException(ex, normalizedKey);
        }
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        if (!string.IsNullOrWhiteSpace(request.IfMatch)
            && !string.Equals(request.IfMatch.Trim(), "*", StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageError.PreconditionFailed,
                "SFTP storage does not track ETags to satisfy an If-Match precondition.",
                storeName: StoreName,
                objectKey: normalizedKey);
        }

        var path = BuildRemotePath(normalizedKey);
#pragma warning disable CA2000, IDISP001 // Ownership of client transfers to StorageReadResult on success.
        var client = CreateClient();
#pragma warning restore CA2000, IDISP001
        try
        {
            return await OpenReadCoreAsync(client, normalizedKey, path, request, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException and not OperationCanceledException)
        {
            client.Dispose();
            throw MapException(ex, normalizedKey);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        CancellationToken cancellationToken = default) =>
        WriteCoreAsync(request, source, progress: null, cancellationToken);

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long> progress,
        CancellationToken cancellationToken = default) =>
        WriteCoreAsync(request, source, progress, cancellationToken);

    public async Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, receipt.Id);
        var path = BuildRemotePath(normalizedKey);

        using var client = CreateClient();
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await DeleteIfPresentAsync(client, path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException and not OperationCanceledException)
        {
            throw MapException(ex, normalizedKey);
        }
    }

    internal static string NormalizeDirectory(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
#pragma warning disable MA0001 // StartsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        if (!value.StartsWith('/')
#pragma warning restore MA0001
            || value.Contains('\0', StringComparison.Ordinal)
            || value.Contains('\\', StringComparison.Ordinal)
            || value.Split('/')
                .Any(static segment =>
                    string.Equals(segment, ".", StringComparison.Ordinal)
                    || string.Equals(segment, "..", StringComparison.Ordinal)))
        {
            throw new ArgumentException("Configure a private absolute SFTP directory.", nameof(value));
        }

        return value.TrimEnd('/');
    }

    internal static byte[] ParseHostKey(string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        var trimmed = fingerprint.Trim();
        if (trimmed.StartsWith("SHA256:", StringComparison.Ordinal))
        {
            trimmed = trimmed[7..];
        }

        var padded = trimmed.PadRight(((trimmed.Length + 3) / 4) * 4, '=');
        var bytes = Convert.FromBase64String(padded);
        if (bytes.Length != SHA256.HashSizeInBytes)
        {
            throw new ArgumentException("Configure the server's SHA-256 host-key fingerprint.", nameof(fingerprint));
        }

        return bytes;
    }

    private static async Task UploadPartialFileAsync(
        SftpClient client,
        string partialPath,
        Stream source,
        long length,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var output = await client.OpenAsync(partialPath, FileMode.CreateNew, FileAccess.Write, cancellationToken)
            .ConfigureAwait(false);
        await using (output.ConfigureAwait(false))
        {
            await StorageStreamHelper.WriteChunksAsync(
                    source,
                    length,
                    StorageStreamHelper.DefaultBufferSize,
                    (
                        _,
                        chunk,
                        _,
                        ct) => output.WriteAsync(chunk.AsMemory(), ct).AsTask(),
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task DeleteIfPresentAsync(
        SftpClient client,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.DeleteFileAsync(path, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CC0004 // Idempotent delete when file is already absent.
        catch (SftpPathNotFoundException)
        {
            // Idempotent delete when file is already absent.
        }
#pragma warning restore CC0004
    }

    private async Task<StorageReadResult> OpenReadCoreAsync(
        SftpClient client,
        string normalizedKey,
        string path,
        StorageReadRequest request,
        CancellationToken cancellationToken)
    {
        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        var attributes = await client.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
        var metadata = BuildMetadata(normalizedKey, attributes);
        var totalLength = attributes.Size;

        StorageContentRange? contentRange = request.Range is { } range
            ? StorageRangeHelper.ResolveRange(totalLength, range, StoreName, normalizedKey)
            : null;

#pragma warning disable IDISP001 // Ownership transfers to StorageReadResult (or BoundedReadStream).
        var raw = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, cancellationToken)
            .ConfigureAwait(false);
#pragma warning restore IDISP001
        if (contentRange is { } cr)
        {
            raw.Position = cr.From;
        }

#pragma warning disable CA2000, IDISP001 // Ownership transfers to StorageReadResult.
        Stream stream = contentRange is { } boundedRange
            ? new BoundedReadStream(raw, boundedRange.Length, leaveOpen: false)
            : raw;
#pragma warning restore CA2000, IDISP001

        return new StorageReadResult(
            stream,
            length: contentRange?.Length ?? totalLength,
            lastModified: metadata.LastModified,
            contentRange: contentRange,
            supportsRange: true,
            metadata: metadata,
            dispose: client.Dispose);
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var finalPath = BuildRemotePath(normalizedKey);
        var partialPath = $"{finalPath}.{Guid.NewGuid():N}.partial";

        using var client = CreateClient();
        var partialCreated = false;
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await EnsureParentDirectoriesAsync(client, normalizedKey, cancellationToken).ConfigureAwait(false);

            if (!request.Overwrite
                && await client.ExistsAsync(finalPath, cancellationToken).ConfigureAwait(false))
            {
                throw new StorageException(
                    StorageError.AlreadyExists,
                    $"SFTP object '{normalizedKey}' already exists.",
                    storeName: StoreName,
                    objectKey: normalizedKey);
            }

            partialCreated = true;
            await UploadPartialFileAsync(client, partialPath, source, request.Length, progress, cancellationToken)
                .ConfigureAwait(false);
            await CommitPartialFileAsync(
                    client,
                    partialPath,
                    finalPath,
                    normalizedKey,
                    request.Overwrite,
                    cancellationToken)
                .ConfigureAwait(false);
            return new StorageWriteReceipt(normalizedKey);
        }
        catch (Exception error)
        {
            if (partialCreated)
            {
                await CleanupPartialAsync(partialPath, error).ConfigureAwait(false);
            }

            if (error is StorageException or OperationCanceledException or AggregateException)
            {
                throw;
            }

            throw MapException(error, normalizedKey);
        }
    }

    private async Task CommitPartialFileAsync(
        SftpClient client,
        string partialPath,
        string finalPath,
        string normalizedKey,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        if (overwrite)
        {
            await DeleteIfPresentAsync(client, finalPath, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            // Use ordinary SSH_FXP_RENAME, not the POSIX overwrite extension.
            await client.RenameFileAsync(partialPath, finalPath, cancellationToken).ConfigureAwait(false);
        }
        catch (SshException ex) when (!overwrite)
        {
            if (await client.ExistsAsync(finalPath, cancellationToken).ConfigureAwait(false))
            {
                throw new StorageException(
                    StorageError.AlreadyExists,
                    $"SFTP object '{normalizedKey}' already exists.",
                    storeName: StoreName,
                    objectKey: normalizedKey,
                    innerException: ex);
            }

            throw;
        }
    }

    private Task CleanupPartialAsync(
        string partialPath,
        Exception originalError) =>
        StorageStreamHelper.CleanupAsync(
            async ct =>
            {
                using var cleanup = CreateClient();
                await cleanup.ConnectAsync(ct).ConfigureAwait(false);
                await DeleteIfPresentAsync(cleanup, partialPath, ct).ConfigureAwait(false);
            },
            originalError);

    private async Task EnsureParentDirectoriesAsync(
        SftpClient client,
        string normalizedKey,
        CancellationToken cancellationToken)
    {
#pragma warning disable MA0001 // LastIndexOf(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        var lastSlash = normalizedKey.LastIndexOf('/');
#pragma warning restore MA0001
        if (lastSlash <= 0)
        {
            return;
        }

        var segments = normalizedKey[..lastSlash].Split('/');
        var current = _directory;
        foreach (var segment in segments)
        {
            current = $"{current}/{segment}";
            if (!await client.ExistsAsync(current, cancellationToken).ConfigureAwait(false))
            {
                await client.CreateDirectoryAsync(current, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private SftpClient CreateClient()
    {
        var client = new SftpClient(_connection);
        client.HostKeyReceived += (
            _,
            key) => key.CanTrust =
            CryptographicOperations.FixedTimeEquals(_hostKey, SHA256.HashData(key.HostKey));
        return client;
    }

    private string BuildRemotePath(string normalizedKey) => $"{_directory}/{normalizedKey}";

    private StorageObjectMetadata BuildMetadata(
        string normalizedKey,
        SftpFileAttributes attributes)
    {
        DateTimeOffset? lastModified = attributes.LastWriteTimeUtc == default
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(attributes.LastWriteTimeUtc, DateTimeKind.Utc));
        return new StorageObjectMetadata(
            StoreName,
            normalizedKey,
            Length: attributes.Size,
            LastModified: lastModified);
    }

    private StorageException MapException(
        Exception ex,
        string objectKey)
    {
        var error = ex switch
        {
            SftpPathNotFoundException => StorageError.NotFound,
            SftpPermissionDeniedException or SshAuthenticationException => StorageError.Unauthorized,
            SshConnectionException => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        return new StorageException(
            error,
            ex.Message,
            storeName: StoreName,
            objectKey: objectKey,
            innerException: ex);
    }
}

using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using FluentFTP;
using FluentFTP.Exceptions;

namespace AdaskoTheBeAsT.Storage.Ftp;

/// <summary>
/// Unified FTPS (TLS by default) / opt-in FTP <see cref="IReadStorage"/> and <see cref="IWriteStorage"/> implementation
/// supporting atomic partial-file uploads, native <c>REST</c> offset byte-range reads, optional SHA-256 certificate
/// pinning, and idempotent deletes.
/// </summary>
public sealed class FtpStorage
    : IReadStorage,
        IWriteStorage
{
    private readonly string _directory;
    private readonly Func<IFtpStorageSession> _sessionFactory;

    public FtpStorage(FtpStorageOptions options)
        : this(options, CreateDefaultFactory(options))
    {
    }

    internal FtpStorage(
        FtpStorageOptions options,
        Func<IFtpStorageSession> sessionFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sessionFactory);
        ValidateOptions(options, out var directory, out _);

        StoreName = options.StoreName;
        _directory = directory;
        _sessionFactory = sessionFactory;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(Ftp);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var path = BuildRemotePath(normalizedKey);

        var session = _sessionFactory();
        await using (session.ConfigureAwait(false))
        {
            try
            {
                await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
                var totalLength = await ResolveExistingFileSizeAsync(session, path, normalizedKey, cancellationToken)
                    .ConfigureAwait(false);
                var lastModified = await session.GetModifiedTimeAsync(path, cancellationToken).ConfigureAwait(false);
                return new StorageObjectMetadata(
                    StoreName,
                    normalizedKey,
                    Length: totalLength,
                    LastModified: lastModified);
            }
            catch (Exception ex) when (ex is not StorageException and not OperationCanceledException)
            {
                throw MapException(ex, normalizedKey);
            }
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
                "FTP storage does not track ETags to satisfy an If-Match precondition.",
                storeName: StoreName,
                objectKey: normalizedKey);
        }

        var path = BuildRemotePath(normalizedKey);
        var session = _sessionFactory();
        try
        {
            return await OpenReadCoreAsync(session, normalizedKey, path, request, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException and not OperationCanceledException)
        {
            await DisposeSessionBestEffortAsync(session).ConfigureAwait(false);
            throw MapException(ex, normalizedKey);
        }
        catch
        {
            await DisposeSessionBestEffortAsync(session).ConfigureAwait(false);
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

        var session = _sessionFactory();
        await using (session.ConfigureAwait(false))
        {
            try
            {
                await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
                await session.DeleteIfExistsAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StorageException and not OperationCanceledException)
            {
                throw MapException(ex, normalizedKey);
            }
        }
    }

    internal static Func<IFtpStorageSession> CreateDefaultFactory(FtpStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options, out _, out var pinnedSha256);
        return () => new FluentFtpStorageSession(options, pinnedSha256);
    }

    internal static void ValidateOptions(
        FtpStorageOptions options,
        out string normalizedDirectory,
        out byte[]? pinnedSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.Port, 65535);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Username);
        ArgumentNullException.ThrowIfNull(options.Password);

        if (options.EncryptionMode == FtpEncryptionMode.None
            && !options.AllowInsecurePlaintext)
        {
            throw new ArgumentException(
                "Plaintext FTP is disabled by default. Use Explicit/Implicit FTPS or set AllowInsecurePlaintext = true.",
                nameof(options));
        }

        if (options.ConnectTimeout <= TimeSpan.Zero
            || options.DataConnectionTimeout <= TimeSpan.Zero
            || options.ReadTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FTP timeouts must be positive.");
        }

        normalizedDirectory = NormalizeDirectory(options.Directory);
        pinnedSha256 = string.IsNullOrWhiteSpace(options.CertificateSha256)
            ? null
            : ParseFingerprint(options.CertificateSha256);
    }

    internal static byte[] ParseFingerprint(string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        var trimmed = fingerprint.Trim();
        if (trimmed.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..].Trim();
        }

        var hexCandidate = trimmed.Replace(":", string.Empty, StringComparison.Ordinal);
        if (hexCandidate.Length == SHA256.HashSizeInBytes * 2
            && hexCandidate.All(Uri.IsHexDigit))
        {
            return Convert.FromHexString(hexCandidate);
        }

        var padded = trimmed.PadRight(((trimmed.Length + 3) / 4) * 4, '=');
        var bytes = Convert.FromBase64String(padded);
        if (bytes.Length != SHA256.HashSizeInBytes)
        {
            throw new ArgumentException("Configure the server certificate's SHA-256 fingerprint.", nameof(fingerprint));
        }

        return bytes;
    }

    private static async Task UploadPartialAsync(
        IFtpStorageSession session,
        string partialPath,
        Stream source,
        long length,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var output = await session.OpenWriteAsync(partialPath, cancellationToken).ConfigureAwait(false);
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

        await session.CompleteWriteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string NormalizeDirectory(string value)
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
            throw new ArgumentException("Configure a private absolute FTP directory.", nameof(value));
        }

        var trimmed = value.TrimEnd('/');
        return trimmed.Length == 0 ? string.Empty : trimmed;
    }

    private static async ValueTask DisposeSessionBestEffortAsync(IFtpStorageSession session)
    {
        try
        {
#pragma warning disable IDISP007 // Session ownership belongs to OpenReadAsync and its returned StorageReadResult.
            await session.DisposeAsync().ConfigureAwait(false);
#pragma warning restore IDISP007
        }
#pragma warning disable CC0004 // Best-effort cleanup; partial range reads can trigger normal 426 abort on FTP control channel.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort cleanup; partial range reads can trigger normal 426 abort on FTP control channel.
        }
#pragma warning restore CC0004
    }

    private async Task<StorageReadResult> OpenReadCoreAsync(
        IFtpStorageSession session,
        string normalizedKey,
        string path,
        StorageReadRequest request,
        CancellationToken cancellationToken)
    {
        await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
        var totalLength = await ResolveExistingFileSizeAsync(session, path, normalizedKey, cancellationToken)
            .ConfigureAwait(false);
        var lastModified = await session.GetModifiedTimeAsync(path, cancellationToken).ConfigureAwait(false);
        var metadata = new StorageObjectMetadata(
            StoreName,
            normalizedKey,
            Length: totalLength,
            LastModified: lastModified);

        StorageContentRange? contentRange = null;
        long restartPosition = 0;
        if (request.Range is { } range)
        {
            var resolved = StorageRangeHelper.ResolveRange(totalLength, range, StoreName, normalizedKey);
            contentRange = resolved;
            restartPosition = resolved.From;
        }

        var raw = await session.OpenReadAsync(path, restartPosition, totalLength, cancellationToken)
            .ConfigureAwait(false);
#pragma warning disable CA2000, IDISP001 // Ownership transfers to StorageReadResult.
        Stream stream = contentRange is { } cr
            ? new BoundedReadStream(raw, cr.Length, leaveOpen: false)
            : raw;
#pragma warning restore CA2000, IDISP001

        return new StorageReadResult(
            stream,
            length: contentRange?.Length ?? totalLength,
            lastModified: lastModified,
            contentRange: contentRange,
            supportsRange: true,
            metadata: metadata,
            disposeAsync: () => DisposeSessionBestEffortAsync(session));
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

        var session = _sessionFactory();
        await using (session.ConfigureAwait(false))
        {
            var partialCreated = false;
            try
            {
                await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
                await EnsureParentDirectoryAsync(session, normalizedKey, cancellationToken).ConfigureAwait(false);

                if (!request.Overwrite
                    && await session.FileExistsAsync(finalPath, cancellationToken).ConfigureAwait(false))
                {
                    throw CreateAlreadyExistsException(finalPath, normalizedKey);
                }

                partialCreated = true;
                await UploadPartialAsync(session, partialPath, source, request.Length, progress, cancellationToken)
                    .ConfigureAwait(false);

                var moved = await session.RenameAsync(partialPath, finalPath, request.Overwrite, cancellationToken)
                    .ConfigureAwait(false);
                if (!moved)
                {
                    throw CreateAlreadyExistsException(finalPath, normalizedKey);
                }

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
    }

    private StorageException CreateAlreadyExistsException(
        string finalPath,
        string normalizedKey) =>
        new(
            StorageError.AlreadyExists,
            $"Destination file '{finalPath}' already exists on the FTP server.",
            storeName: StoreName,
            objectKey: normalizedKey);

    private Task CleanupPartialAsync(
        string partialPath,
        Exception originalError) =>
        StorageStreamHelper.CleanupAsync(
            async ct =>
            {
                var cleanup = _sessionFactory();
                await using (cleanup.ConfigureAwait(false))
                {
                    await cleanup.ConnectAsync(ct).ConfigureAwait(false);
                    await cleanup.DeleteIfExistsAsync(partialPath, ct).ConfigureAwait(false);
                }
            },
            originalError);

    private Task EnsureParentDirectoryAsync(
        IFtpStorageSession session,
        string normalizedKey,
        CancellationToken cancellationToken)
    {
#pragma warning disable MA0001 // LastIndexOf(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        var lastSlash = normalizedKey.LastIndexOf('/');
#pragma warning restore MA0001
        if (lastSlash <= 0)
        {
            return Task.CompletedTask;
        }

        var parentDir = $"{_directory}/{normalizedKey[..lastSlash]}";
        return session.EnsureDirectoryAsync(parentDir, cancellationToken);
    }

    private async Task<long> ResolveExistingFileSizeAsync(
        IFtpStorageSession session,
        string path,
        string normalizedKey,
        CancellationToken cancellationToken)
    {
        var totalLength = await session.GetFileSizeAsync(path, cancellationToken).ConfigureAwait(false);
        if (totalLength >= 0)
        {
            return totalLength;
        }

        if (!await session.FileExistsAsync(path, cancellationToken).ConfigureAwait(false))
        {
            throw new StorageException(
                StorageError.NotFound,
                "The requested FTP object was not found.",
                storeName: StoreName,
                objectKey: normalizedKey);
        }

        return 0;
    }

    private string BuildRemotePath(string normalizedKey) => $"{_directory}/{normalizedKey}";

    private StorageException MapException(
        Exception ex,
        string objectKey)
    {
        var error = ex switch
        {
            FtpAuthenticationException or AuthenticationException => StorageError.Unauthorized,
            SocketException or TimeoutException => StorageError.Unavailable,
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

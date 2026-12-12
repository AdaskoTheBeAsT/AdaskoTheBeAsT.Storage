using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.Smb;

/// <summary>
/// Direct SMB2/SMB3 storage backend without OS CIFS mounts, supporting streaming reads with byte ranges
/// and atomic writes via temporary <c>.partial</c> files.
/// </summary>
public sealed class SmbStorage
    : IReadStorage,
        IWriteStorage
{
    private readonly string[] _directorySegments;
    private readonly string _directoryPrefix;
    private readonly bool _ensureDirectoryExists;
    private readonly int _maxWriteChunkBytes;
    private readonly Func<ISmbStorageSession> _sessionFactory;

    public SmbStorage(SmbStorageOptions options)
        : this(options, CreateDefaultFactory(options))
    {
    }

    internal SmbStorage(
        SmbStorageOptions options,
        Func<ISmbStorageSession> sessionFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sessionFactory);
        ValidateOptions(options, out var segments);
        StoreName = options.StoreName.Trim();
        _directorySegments = segments;
        _directoryPrefix = segments.Length == 0 ? string.Empty : string.Join('\\', segments);
        _ensureDirectoryExists = options.EnsureDirectoryExists;
        _maxWriteChunkBytes = options.MaxWriteChunkBytes;
        _sessionFactory = sessionFactory;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(Smb);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var relativePath = RelativePath(normalizedKey);

        try
        {
            var session = _sessionFactory();
            await using (session.ConfigureAwait(false))
            {
                await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
                var readFile = await session.OpenReadFileAsync(relativePath, cancellationToken).ConfigureAwait(false)
                               ?? throw new StorageException(
                                   StorageError.NotFound,
                                   "The requested SMB file was not found.",
                                   storeName: StoreName,
                                   objectKey: normalizedKey);
                await using (readFile.ConfigureAwait(false))
                {
                    return new StorageObjectMetadata(
                        StoreName,
                        normalizedKey,
                        Length: readFile.Length,
                        LastModified: readFile.LastModified);
                }
            }
        }
        catch (Exception ex) when (ex is not StorageException and not OperationCanceledException
                                       and not ArgumentException)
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
        var relativePath = RelativePath(normalizedKey);
        if (!string.IsNullOrWhiteSpace(request.IfMatch)
            && !string.Equals(request.IfMatch.Trim(), "*", StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageError.PreconditionFailed,
                "SMB storage does not track ETags to satisfy an If-Match precondition.",
                storeName: StoreName,
                objectKey: normalizedKey);
        }

        var session = _sessionFactory();
        try
        {
            await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            var readFile = await session.OpenReadFileAsync(relativePath, cancellationToken).ConfigureAwait(false)
                           ?? throw new StorageException(
                               StorageError.NotFound,
                               "The requested SMB file was not found.",
                               storeName: StoreName,
                               objectKey: normalizedKey);

            return CreateReadResult(session, readFile, normalizedKey, request);
        }
        catch (Exception ex)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            if (ex is StorageException or OperationCanceledException or ArgumentException)
            {
                throw;
            }

            throw MapException(ex, normalizedKey);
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
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return WriteCoreAsync(request, source, progress, cancellationToken);
    }

    public async Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, receipt.Id);
        var path = RelativePath(normalizedKey);
        try
        {
            var session = _sessionFactory();
            await using (session.ConfigureAwait(false))
            {
                await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
                await session.DeleteIfExistsAsync(path, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not StorageException and not OperationCanceledException
                                       and not ArgumentException)
        {
            throw MapException(ex, normalizedKey);
        }
    }

    internal static Func<ISmbStorageSession> CreateDefaultFactory(SmbStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options, out _);
        return () => new Smb2StorageSession(options);
    }

    internal static void ValidateOptions(
        SmbStorageOptions options,
        out string[] segments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.Port, 65535);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ShareName);
        if (options.ShareName.Contains('/', StringComparison.Ordinal)
            || options.ShareName.Contains('\\', StringComparison.Ordinal)
            || options.ShareName.Contains('\0', StringComparison.Ordinal)
            || options.ShareName.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException("Configure a valid SMB share name without path separators.", nameof(options));
        }

        ArgumentNullException.ThrowIfNull(options.Domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Username);
        ArgumentNullException.ThrowIfNull(options.Password);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxWriteChunkBytes);
        if (options.ResponseTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "SMB response timeout must be positive.");
        }

        segments = ParseDirectorySegments(options.Directory);
    }

    private static string[] ParseDirectorySegments(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (directory.Length == 0)
        {
            return [];
        }

        if (directory.Contains('\0', StringComparison.Ordinal)
            || directory.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException("Configure a valid relative SMB subdirectory path.", nameof(directory));
        }

        var segments = directory.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(static segment => segment is "." or ".."))
        {
            throw new ArgumentException(
                "SMB directory path cannot contain relative navigation segments.",
                nameof(directory));
        }

        return segments;
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken token)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var finalPath = RelativePath(normalizedKey);
        var partialPath = $"{finalPath}.{Guid.NewGuid():N}.partial";

        var partialCreated = false;
        try
        {
            var session = _sessionFactory();
            await using (session.ConfigureAwait(false))
            {
                await session.ConnectAsync(token).ConfigureAwait(false);
                await EnsureParentDirectoriesAsync(session, normalizedKey, token).ConfigureAwait(false);

                var openFile = await session.CreateNewFileAsync(partialPath, token).ConfigureAwait(false);
                partialCreated = true;
                await WriteAndRenameAsync(openFile, source, request, finalPath, progress, token).ConfigureAwait(false);
            }

            return new StorageWriteReceipt(normalizedKey);
        }
        catch (Exception error)
        {
            var mapped = error is StorageException or OperationCanceledException or ArgumentException
                ? error
                : MapException(error, normalizedKey);
            if (partialCreated)
            {
                await CleanupPartialAsync(partialPath, mapped).ConfigureAwait(false);
            }

            if (ReferenceEquals(mapped, error))
            {
                throw;
            }

            throw mapped;
        }
    }

    private async Task WriteAndRenameAsync(
        ISmbOpenFile openFile,
        Stream source,
        StorageWriteRequest request,
        string finalPath,
        IProgress<long>? progress,
        CancellationToken token)
    {
        await using (openFile.ConfigureAwait(false))
        {
            var chunkSize = (int)Math.Min(_maxWriteChunkBytes, Math.Max(4096u, openFile.MaxWriteSize));
            await StorageStreamHelper.WriteChunksAsync(
                    source,
                    request.Length,
                    chunkSize,
                    (
                        offset,
                        chunk,
                        _,
                        ct) => openFile.WriteAsync(offset, chunk, ct),
                    progress,
                    token)
                .ConfigureAwait(false);

            await openFile.FlushAsync(token).ConfigureAwait(false);
            await openFile.RenameAsync(finalPath, request.Overwrite, token).ConfigureAwait(false);
            await openFile.CloseAsync(token).ConfigureAwait(false);
        }
    }

    private Task CleanupPartialAsync(
        string partialPath,
        Exception mapped) =>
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
            mapped);

    private StorageReadResult CreateReadResult(
        ISmbStorageSession session,
        ISmbReadFile readFile,
        string normalizedKey,
        StorageReadRequest request)
    {
        try
        {
            var totalLength = readFile.Length;
            StorageContentRange? contentRange = null;
            long startOffset = 0;
            var bytesToRead = totalLength;
            if (request.Range is { } range)
            {
                var resolved = StorageRangeHelper.ResolveRange(totalLength, range, StoreName, normalizedKey);
                contentRange = resolved;
                startOffset = resolved.From;
                bytesToRead = resolved.Length;
            }

            var maxChunk = (int)Math.Min(_maxWriteChunkBytes, Math.Max(4096u, readFile.MaxReadSize));
#pragma warning disable IDISP001 // Ownership transfers to StorageReadResult.
            var stream = new SmbReadStream(readFile, startOffset, bytesToRead, maxChunk);
#pragma warning restore IDISP001
            var metadata = new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: totalLength,
                LastModified: readFile.LastModified);

            return new StorageReadResult(
                stream,
                length: contentRange?.Length ?? totalLength,
                lastModified: readFile.LastModified,
                contentRange: contentRange,
                supportsRange: true,
                metadata: metadata,
                disposeAsync: session.DisposeAsync);
        }
        catch
        {
#pragma warning disable IDISP007, VSTHRD002
            readFile.DisposeAsync().AsTask().GetAwaiter().GetResult();
#pragma warning restore IDISP007, VSTHRD002
            throw;
        }
    }

    private async Task EnsureParentDirectoriesAsync(
        ISmbStorageSession session,
        string normalizedKey,
        CancellationToken token)
    {
        var keySegments = normalizedKey.Split('/');
        var hasKeyDirs = keySegments.Length > 1;
        if (!_ensureDirectoryExists
            && !hasKeyDirs)
        {
            return;
        }

        var current = string.Empty;
        if (_ensureDirectoryExists)
        {
            foreach (var segment in _directorySegments)
            {
                current = current.Length == 0 ? segment : $"{current}\\{segment}";
                await session.EnsureDirectoryAsync(current, token).ConfigureAwait(false);
            }
        }
        else
        {
            current = _directoryPrefix;
        }

        for (var i = 0; i < keySegments.Length - 1; i++)
        {
            current = current.Length == 0 ? keySegments[i] : $"{current}\\{keySegments[i]}";
            await session.EnsureDirectoryAsync(current, token).ConfigureAwait(false);
        }
    }

    private string RelativePath(string normalizedKey)
    {
        var smbKey = normalizedKey.Replace('/', '\\');
        return _directoryPrefix.Length == 0 ? smbKey : $"{_directoryPrefix}\\{smbKey}";
    }

    private StorageException MapException(
        Exception ex,
        string objectKey) =>
        ex switch
        {
            UnauthorizedAccessException => new StorageException(
                StorageError.Unauthorized,
                ex.Message,
                storeName: StoreName,
                objectKey: objectKey,
                innerException: ex),
            _ => new StorageException(
                StorageError.IoFailure,
                ex.Message,
                storeName: StoreName,
                objectKey: objectKey,
                innerException: ex),
        };

    private sealed class SmbReadStream(
        ISmbReadFile file,
        long startOffset,
        long length,
        int maxChunkBytes) : Stream
    {
        private long _offset = startOffset;
        private long _remaining = length;
        private int _disposed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(
            byte[] buffer,
            int offset,
            int count)
        {
            ValidateBufferArguments(buffer, offset, count);
#pragma warning disable VSTHRD002
            return ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0
                || buffer.Length == 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(Math.Min(buffer.Length, maxChunkBytes), _remaining);
            var data = await file.ReadAsync(_offset, toRead, cancellationToken).ConfigureAwait(false);
            if (data.Length == 0)
            {
                _remaining = 0;
                return 0;
            }

            var copyCount = (int)Math.Min(data.Length, Math.Min(buffer.Length, _remaining));
            data.AsSpan(0, copyCount).CopyTo(buffer.Span);
            _offset += copyCount;
            _remaining -= copyCount;
            return copyCount;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(
            long offset,
            SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
#pragma warning disable IDISP007
                await file.DisposeAsync().ConfigureAwait(false);
#pragma warning restore IDISP007
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
#pragma warning disable IDISP007, VSTHRD002
                file.DisposeAsync().AsTask().GetAwaiter().GetResult();
#pragma warning restore IDISP007, VSTHRD002
            }

            base.Dispose(disposing);
        }
    }
}

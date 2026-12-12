using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.FileSystem;

/// <summary>
/// Jailed local filesystem storage backend supporting streaming reads/writes, byte ranges, ETag preconditions,
/// atomic writes, local copy, and opt-in trusted local path resolution.
/// </summary>
public sealed class FileSystemStorage
    : IWriteStorage,
        ILocalFileStorage,
        IServerSideCopyStorage
{
    private const int FileStreamBufferSize = 64 * 1024;
    private const string ObjectNotFoundMessage = "The requested object was not found.";
    private static readonly HashSet<char> InvalidFileNameChars = [.. Path.GetInvalidFileNameChars()];

    private readonly string _rootDirectory;
    private readonly string _rootWithSeparator;
    private readonly bool _computeSha256Metadata;
    private readonly int _maxObjectKeyLength;
    private readonly bool _createDirectoriesOnWrite;

    public FileSystemStorage(FileSystemStorageOptions options)
        : this(
            ValidateOptions(options).StoreName,
            options.RootDirectory,
            options.AllowDirectLocalPath,
            options.ComputeSha256Metadata,
            options.MaxObjectKeyLength,
            options.CreateDirectoriesOnWrite)
    {
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "RootDirectory comes from trusted server-side configuration and is canonicalized once.")]
    public FileSystemStorage(
        string storeName,
        string rootDirectory,
        bool allowDirectLocalPath = false,
        bool computeSha256Metadata = false,
        int maxObjectKeyLength = StorageObjectKeyValidator.DefaultMaxKeyLength,
        bool createDirectoriesOnWrite = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxObjectKeyLength);

        StoreName = storeName.Trim();
        SupportsDirectLocalPath = allowDirectLocalPath;
        _computeSha256Metadata = computeSha256Metadata;
        _maxObjectKeyLength = maxObjectKeyLength;
        _createDirectoriesOnWrite = createDirectoriesOnWrite;

        var fullRoot = Path.GetFullPath(rootDirectory.Trim());
        _rootDirectory = TrimTrailingDirectorySeparator(fullRoot);
#pragma warning disable MA0001 // EndsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        _rootWithSeparator = _rootDirectory.EndsWith(Path.DirectorySeparatorChar)
#pragma warning restore MA0001
            ? _rootDirectory
            : _rootDirectory + Path.DirectorySeparatorChar;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(FileSystem);

    public bool SupportsDirectLocalPath { get; }

    public Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (normalizedKey, fileInfo) = ResolveExistingRegularFile(objectKey);
        return BuildMetadataAsync(normalizedKey, fileInfo, cancellationToken);
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Stream ownership transfers to StorageReadResult on success and is disposed on exception.")]
    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Path is jailed under configured RootDirectory with traversal and reparse-point checks.")]
    [SuppressMessage(
        "Security",
        "SEC0112:Unvalidated file paths are passed to a FileStream API",
        Justification = "Path is jailed under configured RootDirectory with traversal and reparse-point checks.")]
    public Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        var (normalizedKey, fileInfo) = ResolveExistingRegularFile(request.ObjectKey);
#pragma warning disable IDISP001
        var stream = OpenReadStream(normalizedKey, fileInfo.FullName);
#pragma warning restore IDISP001
        return Task.FromResult(CreateReadResult(request, normalizedKey, fileInfo, stream));
    }

    public bool TryResolveTrustedLocalPath(
        string objectKey,
        out string fullPath)
    {
        if (!SupportsDirectLocalPath)
        {
            fullPath = string.Empty;
            return false;
        }

        try
        {
            var (_, fileInfo) = ResolveExistingRegularFile(objectKey);
            fullPath = fileInfo.FullName;
            return true;
        }
        catch (StorageException ex) when (ex.Error is StorageError.NotFound or StorageError.InvalidObjectKey)
        {
            fullPath = string.Empty;
            return false;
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

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Path is jailed under configured RootDirectory with traversal and reparse-point checks.")]
    [SuppressMessage(
        "Security",
        "SEC0116:Unvalidated file paths are passed to a file delete API",
        Justification = "Path is jailed under configured RootDirectory with traversal and reparse-point checks.")]
    public Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        cancellationToken.ThrowIfCancellationRequested();

        var (normalizedKey, targetPath) = ResolvePathForDelete(receipt.Id);
        if (targetPath is null)
        {
            return Task.CompletedTask;
        }

        var fileInfo = new FileInfo(targetPath);
        if (!fileInfo.Exists)
        {
            return Task.CompletedTask;
        }

        ValidateLeafNotSpecial(normalizedKey, fileInfo);
        if (!string.IsNullOrWhiteSpace(receipt.Version))
        {
            var currentVersion = FormatVersion(fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks);
            if (!MatchesTag(currentVersion, receipt.Version))
            {
                throw new StorageException(
                    StorageError.PreconditionFailed,
                    "The file ETag did not match the receipt version during delete.",
                    StoreName,
                    normalizedKey);
            }
        }

        try
        {
            File.Delete(targetPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.CompletedTask;
        }

        return Task.CompletedTask;
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Source and destination paths are jailed under RootDirectory with reparse-point checks.")]
    public async Task<StorageWriteReceipt> CopyAsync(
        string sourceObjectKey,
        string destinationObjectKey,
        bool overwrite = false,
        string? expectedSourceVersion = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (sourceKey, sourceInfo) = ResolveExistingRegularFile(sourceObjectKey);
        var sourceVersion = FormatVersion(sourceInfo.Length, sourceInfo.LastWriteTimeUtc.Ticks);
        if (!string.IsNullOrWhiteSpace(expectedSourceVersion)
            && !MatchesTag(sourceVersion, expectedSourceVersion))
        {
            throw new StorageException(
                StorageError.PreconditionFailed,
                "The source file ETag did not match the supplied expectedSourceVersion.",
                StoreName,
                sourceKey);
        }

        var (destKey, destPath) = ResolvePathForWrite(destinationObjectKey);
        EnsureTargetAllowsWrite(destKey, destPath, overwrite);

        var partialPath = CreatePartialPath(destPath);
        try
        {
            await CopyToPartialAsync(sourceInfo.FullName, partialPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            MovePartialToDestination(destKey, partialPath, destPath, overwrite);
            return CreateReceiptFromFile(destKey, destPath);
        }
        catch
        {
            TryDeleteFile(partialPath);
            throw;
        }
    }

    internal static string FormatVersion(
        long length,
        long lastWriteTimeUtcTicks) =>
        $"\"{length:x}-{lastWriteTimeUtcTicks:x}\"";

    internal static bool MatchesTag(
        string actual,
        string expected)
    {
        var trimmedExpected = expected.Trim();
        if (string.Equals(trimmedExpected, "*", StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(
            actual.Trim().Trim('"'),
            trimmedExpected.TrimStart('W', '/').Trim('"'),
            StringComparison.Ordinal);
    }

    private static FileSystemStorageOptions ValidateOptions(FileSystemStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options;
    }

    private static string TrimTrailingDirectorySeparator(string path)
    {
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root)
            && string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Path is jailed under RootDirectory.")]
    private static StorageWriteReceipt CreateReceiptFromFile(
        string normalizedKey,
        string targetPath)
    {
        var info = new FileInfo(targetPath);
        var version = FormatVersion(info.Length, info.LastWriteTimeUtc.Ticks);
        return new StorageWriteReceipt(normalizedKey, version);
    }

    private static string CreatePartialPath(string targetPath) => $"{targetPath}.{Guid.NewGuid():N}.partial";

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Partial path is generated internally inside the jailed directory.")]
    [SuppressMessage(
        "Security",
        "SEC0116:Unvalidated file paths are passed to a file delete API",
        Justification = "Partial path is generated internally inside the jailed directory.")]
    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _ = ex;
        }
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Source and partial paths are validated and jailed under RootDirectory.")]
    [SuppressMessage(
        "Security",
        "SEC0112:Unvalidated file paths are passed to a FileStream API",
        Justification = "Source and partial paths are validated and jailed under RootDirectory.")]
    private static async Task CopyToPartialAsync(
        string sourcePath,
        string partialPath,
        CancellationToken cancellationToken)
    {
        var sourceStream = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileStreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (sourceStream.ConfigureAwait(false))
        {
            var destStream = new FileStream(
                partialPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                FileStreamBufferSize,
                FileOptions.Asynchronous);
            await using (destStream.ConfigureAwait(false))
            {
                await StorageStreamHelper.CopyAsync(sourceStream, destStream, progress: null, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Path has already passed strict RootDirectory jailing and reparse-point checks.")]
    [SuppressMessage(
        "Security",
        "SEC0112:Unvalidated file paths are passed to a FileStream API",
        Justification = "Path has already passed strict RootDirectory jailing and reparse-point checks.")]
    private static async Task<string> ComputeSha256HexAsync(
        string fullPath,
        CancellationToken cancellationToken)
    {
        var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileStreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexStringLower(hash);
        }
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead)
        {
            throw new ArgumentException("Source stream must be readable.", nameof(source));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var (normalizedKey, targetPath) = ResolvePathForWrite(request.ObjectKey);
        EnsureTargetAllowsWrite(normalizedKey, targetPath, request.Overwrite);

        var partialPath = CreatePartialPath(targetPath);
        try
        {
            await WriteToPartialFileAsync(
                    normalizedKey,
                    partialPath,
                    request.Length,
                    source,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            MovePartialToDestination(normalizedKey, partialPath, targetPath, request.Overwrite);
            return CreateReceiptFromFile(normalizedKey, targetPath);
        }
        catch
        {
            TryDeleteFile(partialPath);
            throw;
        }
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Partial path is generated internally inside the jailed directory.")]
    [SuppressMessage(
        "Security",
        "SEC0112:Unvalidated file paths are passed to a FileStream API",
        Justification = "Partial path is generated internally inside the jailed directory.")]
    private async Task WriteToPartialFileAsync(
        string normalizedKey,
        string partialPath,
        long expectedLength,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var destination = new FileStream(
            partialPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            FileStreamBufferSize,
            FileOptions.Asynchronous);
        await using (destination.ConfigureAwait(false))
        {
            var copied = await StorageStreamHelper.CopyAsync(source, destination, progress, cancellationToken)
                .ConfigureAwait(false);
            if (copied != expectedLength)
            {
                throw new StorageException(
                    StorageError.InvalidRequest,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Written byte count ({copied}) did not match request.Length ({expectedLength})."),
                    StoreName,
                    normalizedKey);
            }
        }
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Partial and destination paths are jailed under RootDirectory.")]
    private void MovePartialToDestination(
        string normalizedKey,
        string partialPath,
        string targetPath,
        bool overwrite)
    {
        try
        {
            File.Move(partialPath, targetPath, overwrite);
        }
        catch (IOException ex) when (!overwrite && File.Exists(targetPath))
        {
            throw new StorageException(
                StorageError.AlreadyExists,
                "The target object already exists and overwrite is disabled.",
                StoreName,
                normalizedKey,
                ex);
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Stream ownership transfers to caller.")]
    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Path is jailed under RootDirectory.")]
    [SuppressMessage(
        "Security",
        "SEC0112:Unvalidated file paths are passed to a FileStream API",
        Justification = "Path is jailed under RootDirectory.")]
    private FileStream OpenReadStream(
        string normalizedKey,
        string fullPath)
    {
        try
        {
            return new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileStreamBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new StorageException(
                StorageError.NotFound,
                ObjectNotFoundMessage,
                StoreName,
                normalizedKey,
                ex);
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Stream ownership transfers to StorageReadResult on success and is disposed on exception.")]
    private StorageReadResult CreateReadResult(
        StorageReadRequest request,
        string normalizedKey,
        FileInfo fileInfo,
        FileStream stream)
    {
        try
        {
            fileInfo.Refresh();
            var totalLength = stream.Length;
            var lastModified = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
            var version = FormatVersion(totalLength, lastModified.UtcTicks);

            if (!string.IsNullOrWhiteSpace(request.IfMatch)
                && !MatchesTag(version, request.IfMatch))
            {
                throw new StorageException(
                    StorageError.PreconditionFailed,
                    "The file ETag did not match the supplied If-Match precondition.",
                    StoreName,
                    normalizedKey);
            }

            var metadata = new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: totalLength,
                ContentType: null,
                Version: version,
                LastModified: lastModified);

            if (request.Range is { } range)
            {
                var contentRange = StorageRangeHelper.ResolveRange(totalLength, range, StoreName, normalizedKey);
                stream.Position = contentRange.From;
#pragma warning disable IDISP001
                Stream bounded = new BoundedReadStream(stream, contentRange.Length, leaveOpen: false);
#pragma warning restore IDISP001
                return new StorageReadResult(
                    bounded,
                    length: contentRange.Length,
                    version: version,
                    lastModified: lastModified,
                    contentRange: contentRange,
                    supportsRange: true,
                    metadata: metadata);
            }

            return new StorageReadResult(
                stream,
                length: totalLength,
                version: version,
                lastModified: lastModified,
                supportsRange: true,
                metadata: metadata);
        }
        catch
        {
#pragma warning disable IDISP007
            stream.Dispose();
#pragma warning restore IDISP007
            throw;
        }
    }

    private async Task<StorageObjectMetadata> BuildMetadataAsync(
        string normalizedKey,
        FileInfo fileInfo,
        CancellationToken cancellationToken)
    {
        var lastModified = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
        var version = FormatVersion(fileInfo.Length, lastModified.UtcTicks);
        var sha256 = _computeSha256Metadata
            ? await ComputeSha256HexAsync(fileInfo.FullName, cancellationToken).ConfigureAwait(false)
            : null;
        return new StorageObjectMetadata(
            StoreName,
            normalizedKey,
            Length: fileInfo.Length,
            ContentType: null,
            Version: version,
            LastModified: lastModified,
            Sha256: sha256);
    }

    private (string NormalizedKey, string[] Segments) ValidateAndSplitKey(string objectKey)
    {
        var normalized = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey, _maxObjectKeyLength);
        if (normalized.Contains(':', StringComparison.Ordinal)
            || Path.IsPathRooted(normalized))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "ObjectKey contains drive prefixes, alternate data stream syntax, or a rooted path.",
                StoreName,
                normalized);
        }

        var segments = normalized.Split('/');
        if (segments.Any(static segment => segment.Any(static ch => InvalidFileNameChars.Contains(ch))))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "ObjectKey segment contains invalid file name characters.",
                StoreName,
                normalized);
        }

        return (normalized, segments);
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "All segments are validated and checked against RootDirectory and reparse points.")]
    private (string NormalizedKey, FileInfo FileInfo) ResolveExistingRegularFile(string objectKey)
    {
        var (normalizedKey, segments) = ValidateAndSplitKey(objectKey);
        EnsureRootDirectorySafe(normalizedKey, createIfMissing: false);

        var parentDir = ResolveIntermediateDirectories(normalizedKey, segments, createIfMissing: false);
        var candidatePath = Path.GetFullPath(Path.Combine(parentDir, segments[^1]));
        EnsureWithinRootBoundary(normalizedKey, candidatePath);

        return (normalizedKey, ValidateExistingLeafFile(normalizedKey, candidatePath));
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "All segments are validated and checked against RootDirectory and reparse points.")]
    private (string NormalizedKey, string TargetPath) ResolvePathForWrite(string objectKey)
    {
        var (normalizedKey, segments) = ValidateAndSplitKey(objectKey);
        EnsureRootDirectorySafe(normalizedKey, createIfMissing: _createDirectoriesOnWrite);

        var parentDir = ResolveIntermediateDirectories(
            normalizedKey,
            segments,
            createIfMissing: _createDirectoriesOnWrite);
        var candidatePath = Path.GetFullPath(Path.Combine(parentDir, segments[^1]));
        EnsureWithinRootBoundary(normalizedKey, candidatePath);
        return (normalizedKey, candidatePath);
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "All segments are validated and checked against RootDirectory and reparse points.")]
    private (string NormalizedKey, string? TargetPath) ResolvePathForDelete(string objectKey)
    {
        var (normalizedKey, segments) = ValidateAndSplitKey(objectKey);
        var rootInfo = new DirectoryInfo(_rootDirectory);
        if (rootInfo.LinkTarget is not null
            || (rootInfo.Exists && rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Configured store root directory cannot be a symbolic link or reparse point.",
                StoreName,
                normalizedKey);
        }

        if (!rootInfo.Exists)
        {
            return (normalizedKey, null);
        }

        var currentPath = _rootDirectory;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            currentPath = Path.Combine(currentPath, segments[i]);
            EnsureWithinRootBoundary(normalizedKey, currentPath);
            var dirInfo = new DirectoryInfo(currentPath);
            if (dirInfo.LinkTarget is not null
                || (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                throw new StorageException(
                    StorageError.InvalidObjectKey,
                    "Symbolic links and directory junctions are not permitted.",
                    StoreName,
                    normalizedKey);
            }

            if (!dirInfo.Exists)
            {
                return (normalizedKey, null);
            }
        }

        var candidatePath = Path.GetFullPath(Path.Combine(currentPath, segments[^1]));
        EnsureWithinRootBoundary(normalizedKey, candidatePath);
        return (normalizedKey, candidatePath);
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Checks trusted RootDirectory for existence and reparse points.")]
    private void EnsureRootDirectorySafe(
        string normalizedKey,
        bool createIfMissing)
    {
        var rootInfo = new DirectoryInfo(_rootDirectory);
        if (rootInfo.LinkTarget is not null)
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Configured store root directory cannot be a symbolic link or reparse point.",
                StoreName,
                normalizedKey);
        }

        if (!rootInfo.Exists)
        {
            if (createIfMissing)
            {
                Directory.CreateDirectory(_rootDirectory);
                rootInfo.Refresh();
            }
            else
            {
                throw new StorageException(
                    StorageError.NotFound,
                    ObjectNotFoundMessage,
                    StoreName,
                    normalizedKey);
            }
        }

        if (rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Configured store root directory cannot be a symbolic link or reparse point.",
                StoreName,
                normalizedKey);
        }
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Intermediate segments are validated and bounded under RootDirectory.")]
    private string ResolveIntermediateDirectories(
        string normalizedKey,
        string[] segments,
        bool createIfMissing)
    {
        var currentPath = _rootDirectory;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            currentPath = Path.Combine(currentPath, segments[i]);
            EnsureWithinRootBoundary(normalizedKey, currentPath);

            var dirInfo = new DirectoryInfo(currentPath);
            if (dirInfo.LinkTarget is not null)
            {
                throw new StorageException(
                    StorageError.InvalidObjectKey,
                    "Symbolic links and directory junctions are not permitted.",
                    StoreName,
                    normalizedKey);
            }

            if (!dirInfo.Exists)
            {
                if (createIfMissing)
                {
                    Directory.CreateDirectory(currentPath);
                    dirInfo.Refresh();
                }
                else
                {
                    throw new StorageException(
                        StorageError.NotFound,
                        ObjectNotFoundMessage,
                        StoreName,
                        normalizedKey);
                }
            }

            if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new StorageException(
                    StorageError.InvalidObjectKey,
                    "Symbolic links and reparse points are not permitted.",
                    StoreName,
                    normalizedKey);
            }
        }

        return currentPath;
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Candidate path has already been bounded under RootDirectory.")]
    private FileInfo ValidateExistingLeafFile(
        string normalizedKey,
        string candidatePath)
    {
        var fileInfo = new FileInfo(candidatePath);
        if (fileInfo.LinkTarget is not null)
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Symbolic links are not permitted.",
                StoreName,
                normalizedKey);
        }

        if (!fileInfo.Exists)
        {
            ValidateMissingLeafNotDirectoryOrLink(normalizedKey, candidatePath);
            throw new StorageException(
                StorageError.NotFound,
                ObjectNotFoundMessage,
                StoreName,
                normalizedKey);
        }

        ValidateLeafNotSpecial(normalizedKey, fileInfo);
        return fileInfo;
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Candidate path has already been bounded under RootDirectory.")]
    private void EnsureTargetAllowsWrite(
        string normalizedKey,
        string candidatePath,
        bool overwrite)
    {
        var fileInfo = new FileInfo(candidatePath);
        if (fileInfo.LinkTarget is not null)
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Symbolic links are not permitted.",
                StoreName,
                normalizedKey);
        }

        if (fileInfo.Exists)
        {
            ValidateLeafNotSpecial(normalizedKey, fileInfo);
            if (!overwrite)
            {
                throw new StorageException(
                    StorageError.AlreadyExists,
                    "The target object already exists and overwrite is disabled.",
                    StoreName,
                    normalizedKey);
            }

            return;
        }

        ValidateMissingLeafNotDirectoryOrLink(normalizedKey, candidatePath);
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Candidate path has already been bounded under RootDirectory.")]
    private void ValidateMissingLeafNotDirectoryOrLink(
        string normalizedKey,
        string candidatePath)
    {
        var maybeDir = new DirectoryInfo(candidatePath);
        if (maybeDir.LinkTarget is not null
            || (maybeDir.Exists && maybeDir.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Symbolic links and directory junctions are not permitted.",
                StoreName,
                normalizedKey);
        }

        if (maybeDir.Exists)
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "ObjectKey must refer to a regular file, not a directory.",
                StoreName,
                normalizedKey);
        }
    }

    private void ValidateLeafNotSpecial(
        string normalizedKey,
        FileInfo fileInfo)
    {
        if (fileInfo.LinkTarget is not null
            || fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || fileInfo.Attributes.HasFlag(FileAttributes.Directory)
            || fileInfo.Attributes.HasFlag(FileAttributes.Device))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "ObjectKey must refer to a regular non-reparse-point file.",
                StoreName,
                normalizedKey);
        }
    }

    private void EnsureWithinRootBoundary(
        string normalizedKey,
        string candidatePath)
    {
        var fullCandidate = Path.GetFullPath(candidatePath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!fullCandidate.StartsWith(_rootWithSeparator, comparison))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Resolved path escapes the configured store root directory.",
                StoreName,
                normalizedKey);
        }
    }
}

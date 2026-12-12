using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using SMBLibrary;
using SMBLibrary.Client;

namespace AdaskoTheBeAsT.Storage.Smb;

internal sealed class Smb2StorageSession(SmbStorageOptions options) : ISmbStorageSession
{
#pragma warning disable S3011 // SMBLibrary only exposes non-default DirectTCP port via an internal Connect overload.
    private static readonly MethodInfo? ConnectWithPortMethod = typeof(SMB2Client).GetMethod(
        "Connect",
        BindingFlags.Instance | BindingFlags.NonPublic,
        binder: null,
        types: [typeof(IPAddress), typeof(SMBTransportType), typeof(int)],
        modifiers: null);
#pragma warning restore S3011

    private SMB2Client? _client;
    private ISMBFileStore? _fileStore;

    public async Task ConnectAsync(CancellationToken token)
    {
        var address = await ResolveAddressAsync(options.Host, options.StoreName, token).ConfigureAwait(false);
        await Task.Run(
                () => ConnectSynchronously(address, token),
                token)
            .ConfigureAwait(false);
    }

    public Task EnsureDirectoryAsync(
        string relativePath,
        CancellationToken token) =>
        Task.Run(
            () =>
            {
                token.ThrowIfCancellationRequested();
                var store = RequireStore();
                var status = store.CreateFile(
                    out var handle,
                    out _,
                    relativePath,
                    AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
                    SMBLibrary.FileAttributes.Directory,
                    ShareAccess.Read | ShareAccess.Write,
                    CreateDisposition.FILE_OPEN_IF,
                    CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT,
                    securityContext: null);
                if (status != NTStatus.STATUS_SUCCESS)
                {
                    throw new StorageException(
                        StorageError.IoFailure,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Unable to ensure SMB directory '{relativePath}': {status}."),
                        storeName: options.StoreName);
                }

                store.CloseFile(handle);
            },
            token);

    public Task<ISmbOpenFile> CreateNewFileAsync(
        string relativePath,
        CancellationToken token) =>
        Task.Run<ISmbOpenFile>(
            () =>
            {
                token.ThrowIfCancellationRequested();
                var store = RequireStore();
                var status = store.CreateFile(
                    out var handle,
                    out _,
                    relativePath,
                    AccessMask.GENERIC_WRITE | AccessMask.DELETE | AccessMask.SYNCHRONIZE,
                    SMBLibrary.FileAttributes.Normal,
                    ShareAccess.None,
                    CreateDisposition.FILE_CREATE,
                    CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT,
                    securityContext: null);
                if (status != NTStatus.STATUS_SUCCESS)
                {
                    throw new StorageException(
                        StorageError.IoFailure,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Unable to create SMB file '{relativePath}': {status}."),
                        storeName: options.StoreName);
                }

                return new Smb2OpenFile(store, handle, options.StoreName);
            },
            token);

    public Task<ISmbReadFile?> OpenReadFileAsync(
        string relativePath,
        CancellationToken token) =>
        Task.Run<ISmbReadFile?>(
            () => OpenReadFileSynchronously(relativePath, token),
            token);

    public Task DeleteIfExistsAsync(
        string relativePath,
        CancellationToken token) =>
        Task.Run(
            () => DeleteIfExistsSynchronously(relativePath, token),
            token);

    public ValueTask DisposeAsync()
    {
        try
        {
            _fileStore?.Disconnect();
        }
        catch (Exception ex)
        {
            _ = ex;
        }
        finally
        {
            _fileStore = null;
        }

        try
        {
            if (_client is not null)
            {
                _client.Logoff();
                _client.Disconnect();
            }
        }
        catch (Exception ex)
        {
            _ = ex;
        }
        finally
        {
            _client = null;
        }

        return ValueTask.CompletedTask;
    }

    private static bool ConnectClient(
        SMB2Client client,
        IPAddress address,
        int port)
    {
        if (port == SMB2Client.DirectTCPPort)
        {
            return client.Connect(address, SMBTransportType.DirectTCPTransport);
        }

        if (ConnectWithPortMethod is null)
        {
            throw new NotSupportedException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Connecting to non-default SMB port {port} is not supported by the loaded SMBLibrary version."));
        }

        return (bool)(ConnectWithPortMethod.Invoke(client, [address, SMBTransportType.DirectTCPTransport, port])
                      ?? false);
    }

    private static async Task<IPAddress> ResolveAddressAsync(
        string host,
        string storeName,
        CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var parsed))
        {
            return parsed;
        }

        var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        return addresses.FirstOrDefault(static a => a.AddressFamily == AddressFamily.InterNetwork)
               ?? addresses.FirstOrDefault()
               ?? throw new StorageException(
                   StorageError.Unavailable,
                   string.Create(CultureInfo.InvariantCulture, $"Unable to resolve SMB host '{host}'."),
                   storeName: storeName);
    }

    private static DateTimeOffset? TryReadLastModifiedUtc(
        ISMBFileStore store,
        object handle)
    {
        if (store.GetFileInformation(out var basicInfo, handle, FileInformationClass.FileBasicInformation)
            == NTStatus.STATUS_SUCCESS
            && basicInfo is FileBasicInformation basic
            && basic.LastWriteTime.Time is { } writeTime)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(writeTime, DateTimeKind.Utc));
        }

        return null;
    }

    private void ConnectSynchronously(
        IPAddress address,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var timeoutMs = (int)Math.Clamp(options.ResponseTimeout.TotalMilliseconds, 1, int.MaxValue);
        var client = new SMB2Client(timeoutMs, options.EnableSmb311);
        var connected = ConnectClient(client, address, options.Port);
        if (!connected)
        {
            client.Disconnect();
            throw new StorageException(
                StorageError.Unavailable,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unable to connect to SMB server '{options.Host}:{options.Port}'."),
                storeName: options.StoreName);
        }

        var loginStatus = client.Login(options.Domain, options.Username, options.Password);
        if (loginStatus != NTStatus.STATUS_SUCCESS)
        {
            client.Disconnect();
            throw new StorageException(
                StorageError.Unauthorized,
                string.Create(CultureInfo.InvariantCulture, $"SMB login failed with status {loginStatus}."),
                storeName: options.StoreName);
        }

        var store = client.TreeConnect(options.ShareName, out var treeStatus);
        if (store is null
            || treeStatus != NTStatus.STATUS_SUCCESS)
        {
            client.Logoff();
            client.Disconnect();
            throw new StorageException(
                StorageError.Unavailable,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unable to connect to SMB share '{options.ShareName}': {treeStatus}."),
                storeName: options.StoreName);
        }

        _client = client;
        _fileStore = store;
    }

    private ISmbReadFile? OpenReadFileSynchronously(
        string relativePath,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var store = RequireStore();
        var status = store.CreateFile(
            out var handle,
            out _,
            relativePath,
            AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
            SMBLibrary.FileAttributes.Normal,
            ShareAccess.Read,
            CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT,
            securityContext: null);

        if (status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND)
        {
            return null;
        }

        if (status != NTStatus.STATUS_SUCCESS)
        {
            throw new StorageException(
                StorageError.IoFailure,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unable to open SMB file '{relativePath}' for reading: {status}."),
                storeName: options.StoreName);
        }

        try
        {
            var infoStatus = store.GetFileInformation(
                out var info,
                handle,
                FileInformationClass.FileStandardInformation);
            if (infoStatus != NTStatus.STATUS_SUCCESS
                || info is not FileStandardInformation standardInfo)
            {
                throw new StorageException(
                    StorageError.IoFailure,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Unable to query SMB file length for '{relativePath}': {infoStatus}."),
                    storeName: options.StoreName);
            }

            var lastModified = TryReadLastModifiedUtc(store, handle);
            return new Smb2ReadFile(store, handle, standardInfo.EndOfFile, lastModified, options.StoreName);
        }
        catch
        {
            store.CloseFile(handle);
            throw;
        }
    }

    private void DeleteIfExistsSynchronously(
        string relativePath,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var store = RequireStore();
        var status = store.CreateFile(
            out var handle,
            out _,
            relativePath,
            AccessMask.DELETE | AccessMask.SYNCHRONIZE,
            SMBLibrary.FileAttributes.Normal,
            ShareAccess.Delete,
            CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT,
            securityContext: null);

        if (status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND)
        {
            return;
        }

        if (status != NTStatus.STATUS_SUCCESS)
        {
            throw new StorageException(
                StorageError.IoFailure,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unable to open SMB file '{relativePath}' for deletion: {status}."),
                storeName: options.StoreName);
        }

        try
        {
            var deleteStatus = store.SetFileInformation(
                handle,
                new FileDispositionInformation
                {
                    DeletePending = true,
                });
            if (deleteStatus != NTStatus.STATUS_SUCCESS)
            {
                throw new StorageException(
                    StorageError.IoFailure,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Unable to mark SMB file '{relativePath}' for deletion: {deleteStatus}."),
                    storeName: options.StoreName);
            }
        }
        finally
        {
            store.CloseFile(handle);
        }
    }

    private ISMBFileStore RequireStore() =>
        _fileStore ?? throw new InvalidOperationException("SMB session is not connected.");

    private sealed class Smb2OpenFile(
        ISMBFileStore store,
        object handle,
        string storeName) : ISmbOpenFile
    {
        private bool _closed;

        public uint MaxWriteSize => store.MaxWriteSize;

        public Task WriteAsync(
            long offset,
            ArraySegment<byte> chunk,
            CancellationToken token) =>
            Task.Run(
                () =>
                {
                    var remaining = chunk.Count;
                    var localOffset = 0;
                    while (remaining > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        var toWrite = (int)Math.Min(remaining, Math.Max(4096u, store.MaxWriteSize));
                        byte[] payload;
                        if (localOffset == 0
                            && chunk.Offset == 0
                            && toWrite == chunk.Array!.Length)
                        {
                            payload = chunk.Array;
                        }
                        else
                        {
                            payload = new byte[toWrite];
                            Buffer.BlockCopy(chunk.Array!, chunk.Offset + localOffset, payload, 0, toWrite);
                        }

                        var status = store.WriteFile(out var written, handle, offset + localOffset, payload);
                        if (status != NTStatus.STATUS_SUCCESS
                            || written <= 0)
                        {
                            throw new StorageException(
                                StorageError.IoFailure,
                                string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"SMB write failed at offset {offset + localOffset}: {status}."),
                                storeName: storeName);
                        }

                        localOffset += written;
                        remaining -= written;
                    }
                },
                token);

        public Task FlushAsync(CancellationToken token) =>
            Task.Run(
                () =>
                {
                    token.ThrowIfCancellationRequested();
                    var status = store.FlushFileBuffers(handle);
                    if (status is not (NTStatus.STATUS_SUCCESS or NTStatus.STATUS_NOT_IMPLEMENTED
                        or NTStatus.STATUS_NOT_SUPPORTED))
                    {
                        throw new StorageException(
                            StorageError.IoFailure,
                            string.Create(CultureInfo.InvariantCulture, $"SMB flush failed: {status}."),
                            storeName: storeName);
                    }
                },
                token);

        public Task RenameAsync(
            string destinationRelativePath,
            bool overwrite,
            CancellationToken token) =>
            Task.Run(
                () =>
                {
                    token.ThrowIfCancellationRequested();
                    var rename = new FileRenameInformationType2
                    {
                        ReplaceIfExists = overwrite,
                        FileName = destinationRelativePath,
                    };
                    var status = store.SetFileInformation(handle, rename);
                    if (status == NTStatus.STATUS_OBJECT_NAME_COLLISION)
                    {
                        throw new StorageException(
                            StorageError.AlreadyExists,
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"Destination file '{destinationRelativePath}' already exists on the SMB share."),
                            storeName: storeName);
                    }

                    if (status != NTStatus.STATUS_SUCCESS)
                    {
                        throw new StorageException(
                            StorageError.IoFailure,
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"SMB rename to '{destinationRelativePath}' failed: {status}."),
                            storeName: storeName);
                    }
                },
                token);

        public Task CloseAsync(CancellationToken token)
        {
            if (_closed)
            {
                return Task.CompletedTask;
            }

            _closed = true;
            return Task.Run(
                () =>
                {
                    var status = store.CloseFile(handle);
                    if (status != NTStatus.STATUS_SUCCESS)
                    {
                        throw new StorageException(
                            StorageError.IoFailure,
                            string.Create(CultureInfo.InvariantCulture, $"SMB close failed: {status}."),
                            storeName: storeName);
                    }
                },
                token);
        }

        public ValueTask DisposeAsync()
        {
            if (!_closed)
            {
                _closed = true;
                try
                {
                    store.CloseFile(handle);
                }
                catch (Exception ex)
                {
                    _ = ex;
                }
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class Smb2ReadFile(
        ISMBFileStore store,
        object handle,
        long length,
        DateTimeOffset? lastModified,
        string storeName) : ISmbReadFile
    {
        private int _closed;

        public long Length { get; } = length;

        public DateTimeOffset? LastModified { get; } = lastModified;

        public uint MaxReadSize => store.MaxReadSize;

        public Task<byte[]> ReadAsync(
            long offset,
            int maxBytes,
            CancellationToken token) =>
            Task.Run(
                () =>
                {
                    token.ThrowIfCancellationRequested();
                    var toRead = (int)Math.Min(maxBytes, Math.Max(4096u, store.MaxReadSize));
                    var status = store.ReadFile(out var data, handle, offset, toRead);
                    if (status == NTStatus.STATUS_END_OF_FILE)
                    {
                        return [];
                    }

                    if (status != NTStatus.STATUS_SUCCESS)
                    {
                        throw new StorageException(
                            StorageError.IoFailure,
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"SMB read failed at offset {offset}: {status}."),
                            storeName: storeName);
                    }

                    return data ?? [];
                },
                token);

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                try
                {
                    store.CloseFile(handle);
                }
                catch (Exception ex)
                {
                    _ = ex;
                }
            }

            return ValueTask.CompletedTask;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using SMBLibrary;
using SMBLibrary.Client;
using Xunit;
using FileAttributes = SMBLibrary.FileAttributes;

namespace AdaskoTheBeAsT.Storage.Smb.Test;

public sealed class Smb2StorageSessionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UnconnectedSessionThrowsInvalidOperationAndDisposeIsSafeAsync()
    {
        await using var session = new Smb2StorageSession(CreateOptions());
        var ensureAct = async () => await session.EnsureDirectoryAsync("dir", Token);
        await ensureAct.Should().ThrowAsync<InvalidOperationException>();

        var createAct = async () => await session.CreateNewFileAsync("a.bin", Token);
        await createAct.Should().ThrowAsync<InvalidOperationException>();

        var openAct = async () => await session.OpenReadFileAsync("a.bin", Token);
        await openAct.Should().ThrowAsync<InvalidOperationException>();

        var delAct = async () => await session.DeleteIfExistsAsync("a.bin", Token);
        await delAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task EnsureDirectoryAndDeleteIfExistsCoverSuccessMissingAndErrorPathsAsync()
    {
        var store = new FakeSmbFileStore();
        await using var session = new Smb2StorageSession(CreateOptions(), store);

        // EnsureDirectoryAsync success + failure
        await session.EnsureDirectoryAsync("a\\b", Token);
        store.ClosedHandles.Should().Be(1);

        store.CreateFileStatus = NTStatus.STATUS_ACCESS_DENIED;
        var ensureFail = async () => await session.EnsureDirectoryAsync("a\\b", Token);
        (await ensureFail.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // DeleteIfExistsAsync: not found & path not found are no-ops
        store.CreateFileStatus = NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
        await session.DeleteIfExistsAsync("missing.bin", Token);

        store.CreateFileStatus = NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
        await session.DeleteIfExistsAsync("missing\\file.bin", Token);

        // DeleteIfExistsAsync: open error
        store.CreateFileStatus = NTStatus.STATUS_SHARING_VIOLATION;
        var delOpenFail = async () => await session.DeleteIfExistsAsync("locked.bin", Token);
        (await delOpenFail.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // DeleteIfExistsAsync: SetFileInformation success
        store.CreateFileStatus = NTStatus.STATUS_SUCCESS;
        store.SetFileInfoStatus = NTStatus.STATUS_SUCCESS;
        await session.DeleteIfExistsAsync("ok.bin", Token);
        store.LastSetFileInfo.Should().BeOfType<FileDispositionInformation>();

        // DeleteIfExistsAsync: SetFileInformation failure still closes handle
        var closedBefore = store.ClosedHandles;
        store.SetFileInfoStatus = NTStatus.STATUS_ACCESS_DENIED;
        var delSetFail = async () => await session.DeleteIfExistsAsync("err.bin", Token);
        (await delSetFail.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
        store.ClosedHandles.Should().Be(closedBefore + 1);

        // Session DisposeAsync swallows disconnect exceptions
        store.ThrowOnDisconnect = true;
        await session.DisposeAsync();
    }

    [Fact]
    public async Task CreateNewFileAndOpenFileCoverWriteChunkingFlushRenameCloseAndDisposeAsync()
    {
        var store = new FakeSmbFileStore
        {
            MaxWriteSize = 4096,
        };
        await using var session = new Smb2StorageSession(CreateOptions(), store);

        // CreateNewFileAsync failure
        store.CreateFileStatus = NTStatus.STATUS_DISK_FULL;
        var createFail = async () => await session.CreateNewFileAsync("f.bin", Token);
        (await createFail.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // CreateNewFileAsync success
        store.CreateFileStatus = NTStatus.STATUS_SUCCESS;
        await using (var openFile = await session.CreateNewFileAsync("f.bin", Token))
        {
            openFile.MaxWriteSize.Should().Be(4096u);

            // Fast path: full array segment starting at 0 fitting in MaxWriteSize
            var exact = new byte[128];
            Array.Fill(exact, (byte)7);
            await openFile.WriteAsync(0, new ArraySegment<byte>(exact), Token);
            store.WrittenChunks.Should().ContainSingle().Which.Should().HaveCount(128);

            // Multi-chunk sliced write path (buffer copy branch)
            var large = new byte[9000];
            Array.Fill(large, (byte)3);
            await openFile.WriteAsync(128, new ArraySegment<byte>(large, 100, 8500), Token);
            store.WrittenChunks.Should().HaveCount(4);

            // Write error & zero bytes written
            store.WriteStatus = NTStatus.STATUS_ACCESS_DENIED;
            var writeErr = async () => await openFile.WriteAsync(0, new ArraySegment<byte>(exact), Token);
            (await writeErr.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

            store.WriteStatus = NTStatus.STATUS_SUCCESS;
            store.WriteZeroBytes = true;
            var zeroErr = async () => await openFile.WriteAsync(0, new ArraySegment<byte>(exact), Token);
            (await zeroErr.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
            store.WriteZeroBytes = false;

            // FlushAsync: SUCCESS, NOT_IMPLEMENTED, NOT_SUPPORTED, error
            store.FlushStatus = NTStatus.STATUS_SUCCESS;
            await openFile.FlushAsync(Token);
            store.FlushStatus = NTStatus.STATUS_NOT_IMPLEMENTED;
            await openFile.FlushAsync(Token);
            store.FlushStatus = NTStatus.STATUS_NOT_SUPPORTED;
            await openFile.FlushAsync(Token);
            store.FlushStatus = NTStatus.STATUS_ACCESS_DENIED;
            var flushErr = async () => await openFile.FlushAsync(Token);
            (await flushErr.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

            // RenameAsync: SUCCESS, COLLISION -> AlreadyExists, other -> IoFailure
            store.SetFileInfoStatus = NTStatus.STATUS_SUCCESS;
            await openFile.RenameAsync("dest.bin", overwrite: true, Token);
            store.LastSetFileInfo.Should().BeOfType<FileRenameInformationType2>();

            store.SetFileInfoStatus = NTStatus.STATUS_OBJECT_NAME_COLLISION;
            var collision = async () => await openFile.RenameAsync("dest.bin", overwrite: false, Token);
            (await collision.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.AlreadyExists);

            store.SetFileInfoStatus = NTStatus.STATUS_ACCESS_DENIED;
            var renameErr = async () => await openFile.RenameAsync("dest.bin", overwrite: true, Token);
            (await renameErr.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

            // CloseAsync success + idempotent second call
            store.CloseStatus = NTStatus.STATUS_SUCCESS;
            await openFile.CloseAsync(Token);
            var closedCount = store.ClosedHandles;
            await openFile.CloseAsync(Token);
            store.ClosedHandles.Should().Be(closedCount);
        }

        // CloseAsync error path
        await using (var failingClose = await session.CreateNewFileAsync("c.bin", Token))
        {
            store.CloseStatus = NTStatus.STATUS_ACCESS_DENIED;
            var closeErr = async () => await failingClose.CloseAsync(Token);
            (await closeErr.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
        }

        // DisposeAsync closes unclosed handle and swallows exceptions
        store.CloseStatus = NTStatus.STATUS_SUCCESS;
        store.ThrowOnClose = true;
        await using (var unclosed = await session.CreateNewFileAsync("u.bin", Token))
        {
            unclosed.MaxWriteSize.Should().Be(4096u);
        }
    }

    [Fact]
    public async Task OpenReadFileAndReadFileCoverMetadataReadsEofErrorsAndDisposeAsync()
    {
        var store = new FakeSmbFileStore
        {
            MaxReadSize = 4096,
            ReadData = [1, 2, 3, 4, 5],
            StandardInfo = new FileStandardInformation
            {
                EndOfFile = 5,
            },
            BasicInfo = new FileBasicInformation
            {
                LastWriteTime = new DateTime(2026, 4, 2, 10, 0, 0, DateTimeKind.Utc),
            },
        };
        await using var session = new Smb2StorageSession(CreateOptions(), store);

        // Not found / path not found -> null
        store.CreateFileStatus = NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
        (await session.OpenReadFileAsync("m.bin", Token)).Should().BeNull();

        store.CreateFileStatus = NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
        (await session.OpenReadFileAsync("d\\m.bin", Token)).Should().BeNull();

        // Other open error -> IoFailure
        store.CreateFileStatus = NTStatus.STATUS_ACCESS_DENIED;
        var openErr = async () => await session.OpenReadFileAsync("x.bin", Token);
        (await openErr.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // GetFileInformation (StandardInfo) error -> closes handle & throws IoFailure
        store.CreateFileStatus = NTStatus.STATUS_SUCCESS;
        store.StandardInfoStatus = NTStatus.STATUS_ACCESS_DENIED;
        var closedBefore = store.ClosedHandles;
        var stdErr = async () => await session.OpenReadFileAsync("x.bin", Token);
        (await stdErr.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
        store.ClosedHandles.Should().Be(closedBefore + 1);

        // Success with BasicInfo unavailable -> LastModified is null
        store.StandardInfoStatus = NTStatus.STATUS_SUCCESS;
        store.BasicInfoStatus = NTStatus.STATUS_NOT_SUPPORTED;
        await using (var rfNoMod = await session.OpenReadFileAsync("x.bin", Token))
        {
            rfNoMod.Should().NotBeNull();
            rfNoMod.LastModified.Should().BeNull();
            rfNoMod.Length.Should().Be(5);
            rfNoMod.MaxReadSize.Should().Be(4096u);
        }

        // Success with BasicInfo available + ReadAsync data, EOF, null data, error, and DisposeAsync swallowing error
        store.BasicInfoStatus = NTStatus.STATUS_SUCCESS;
        await using var rf = await session.OpenReadFileAsync("x.bin", Token);
        rf.Should().NotBeNull();
        rf.LastModified.Should().Be(new DateTimeOffset(2026, 4, 2, 10, 0, 0, TimeSpan.Zero));

        (await rf.ReadAsync(0, 10, Token)).Should().Equal(1, 2, 3, 4, 5);

        store.ReadStatus = NTStatus.STATUS_END_OF_FILE;
        (await rf.ReadAsync(5, 10, Token)).Should().BeEmpty();

        store.ReadStatus = NTStatus.STATUS_SUCCESS;
        store.ReadData = null;
        (await rf.ReadAsync(0, 10, Token)).Should().BeEmpty();

        store.ReadStatus = NTStatus.STATUS_ACCESS_DENIED;
        var readErr = async () => await rf.ReadAsync(0, 10, Token);
        (await readErr.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        store.ThrowOnClose = true;
        await DisposeTwiceAsync(rf);
    }

    [Fact]
    public async Task ConnectAsyncCoversIpAndDnsResolutionAndRefusedNonDefaultPortAsync()
    {
        // Reserve and immediately release an ephemeral loopback port so TCP connect fails quickly.
        int closedPort;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            closedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
        }

        await using (var ipSession = new Smb2StorageSession(CreateOptions(host: "127.0.0.1", port: closedPort)))
        {
            var act = async () => await ipSession.ConnectAsync(Token);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);
        }

        await using (var dnsSession = new Smb2StorageSession(CreateOptions(host: "localhost", port: closedPort)))
        {
            var act = async () => await dnsSession.ConnectAsync(Token);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);
        }
    }

    [Fact]
    public async Task SmbStorageOptionsDiFactoryErrorMappingAndSyncReadStreamBranchesWorkAsync()
    {
        // DI factory overload (valid + null)
        var services = new ServiceCollection();
        services.AddStorageSmb(_ => CreateOptions());
        await using (var sp = services.BuildServiceProvider())
        {
            sp.GetRequiredService<IStorageStoreResolver>().Resolve("smb-test").Should().BeOfType<SmbStorage>();
        }

        var nullServices = new ServiceCollection();
        nullServices.AddStorageSmb(_ => null!);
        await using (var spNull = nullServices.BuildServiceProvider())
        {
            var act = () => spNull.GetRequiredService<IStorageStoreResolver>();
            act.Should().Throw<InvalidOperationException>();
        }

        // Options validation branches
        Action badPort = () => _ = new SmbStorage(CreateOptions(port: 0));
        badPort.Should().Throw<ArgumentOutOfRangeException>();
        Action badChunk = () => _ = new SmbStorage(
            new SmbStorageOptions
            {
                Host = "h",
                ShareName = "s",
                Username = "u",
                Password = "p",
                MaxWriteChunkBytes = 0,
            });
        badChunk.Should().Throw<ArgumentOutOfRangeException>();
        Action badTimeout = () => _ = new SmbStorage(
            new SmbStorageOptions
            {
                Host = "h",
                ShareName = "s",
                Username = "u",
                Password = "p",
                ResponseTimeout = TimeSpan.Zero,
            });
        badTimeout.Should().Throw<ArgumentOutOfRangeException>();

        // Error mapping (UnauthorizedAccessException -> Unauthorized, IOException -> IoFailure)
        var unauthStore = new SmbStorage(
            CreateOptions(),
            () => new FailingSession(new UnauthorizedAccessException("denied")));
        var metaUnauth = async () => await unauthStore.GetMetadataAsync("a.txt", Token);
        (await metaUnauth.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unauthorized);

        var openUnauth = async () => await unauthStore.OpenReadAsync(new StorageReadRequest("a.txt"), Token);
        (await openUnauth.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unauthorized);

        var delUnauth = async () => await unauthStore.DeleteAsync(new StorageWriteReceipt("a.txt"), Token);
        (await delUnauth.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unauthorized);

        var ioStore = new SmbStorage(CreateOptions(), () => new FailingSession(new IOException("broken")));
        await using (var ms = new MemoryStream([1, 2, 3]))
        {
            var writeIo = async () => await ioStore.WriteAsync(
                new StorageWriteRequest("a.txt", "application/octet-stream", 3),
                ms,
                Token);
            (await writeIo.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
        }

        // SmbReadStream sync Read + sync Dispose + early EOF
        var earlyEofStore = new SmbStorage(
            CreateOptions(ensureDir: false, directory: string.Empty),
            () => new SingleFileSession([10, 20, 30], reportedLength: 10));
        await using var readRes = await earlyEofStore.OpenReadAsync(new StorageReadRequest("x.bin"), Token);
        ReadAllSyncAndDispose(readRes.Content).Should().Equal(10, 20, 30);
    }

    private static SmbStorageOptions CreateOptions(
        string host = "127.0.0.1",
        int port = 445,
        bool ensureDir = false,
        string directory = "") =>
        new()
        {
            StoreName = "smb-test",
            Host = host,
            Port = port,
            ShareName = "uploads",
            Directory = directory,
            Username = "user",
            Password = "secret",
            EnsureDirectoryExists = ensureDir,
            ResponseTimeout = TimeSpan.FromSeconds(1),
        };

    [SuppressMessage(
        "IDisposableAnalyzers.Correctness",
        "IDISP007:Don't dispose injected",
        Justification = "Test helper intentionally exercises idempotent DisposeAsync().")]
    private static async Task DisposeTwiceAsync(IAsyncDisposable disposable)
    {
        await disposable.DisposeAsync();
        await disposable.DisposeAsync();
    }

    [SuppressMessage(
        "IDisposableAnalyzers.Correctness",
        "IDISP007:Don't dispose injected",
        Justification = "Test helper intentionally exercises synchronous Stream.Dispose().")]
    private static byte[] ReadAllSyncAndDispose(Stream stream)
    {
        var buf = new byte[16];
        var first = stream.Read(buf, 0, 2);
        var second = stream.Read(buf, 2, 10);
        var eof = stream.Read(buf, 0, 4);
        eof.Should().Be(0);
        stream.Dispose();
        return buf[..(first + second)];
    }

    private sealed class FailingSession(Exception toThrow) : ISmbStorageSession
    {
        public Task ConnectAsync(CancellationToken token) => Task.FromException(toThrow);

        public Task EnsureDirectoryAsync(
            string relativePath,
            CancellationToken token) =>
            Task.CompletedTask;

        public Task<ISmbOpenFile> CreateNewFileAsync(
            string relativePath,
            CancellationToken token) =>
            Task.FromException<ISmbOpenFile>(toThrow);

        public Task<ISmbReadFile?> OpenReadFileAsync(
            string relativePath,
            CancellationToken token) =>
            Task.FromException<ISmbReadFile?>(toThrow);

        public Task DeleteIfExistsAsync(
            string relativePath,
            CancellationToken token) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SingleFileSession(
        byte[] actualBytes,
        long reportedLength) : ISmbStorageSession
    {
        public Task ConnectAsync(CancellationToken token) => Task.CompletedTask;

        public Task EnsureDirectoryAsync(
            string relativePath,
            CancellationToken token) =>
            Task.CompletedTask;

        public Task<ISmbOpenFile> CreateNewFileAsync(
            string relativePath,
            CancellationToken token) =>
            throw new NotSupportedException();

        public Task<ISmbReadFile?> OpenReadFileAsync(
            string relativePath,
            CancellationToken token) =>
            Task.FromResult<ISmbReadFile?>(new ShortReadFile(actualBytes, reportedLength));

        public Task DeleteIfExistsAsync(
            string relativePath,
            CancellationToken token) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class ShortReadFile(
            byte[] data,
            long length) : ISmbReadFile
        {
            public long Length => length;

            public DateTimeOffset? LastModified => null;

            public uint MaxReadSize => 4096;

            public Task<byte[]> ReadAsync(
                long offset,
                int maxBytes,
                CancellationToken token)
            {
                if (offset >= data.Length)
                {
                    return Task.FromResult<byte[]>([]);
                }

                var take = (int)Math.Min(maxBytes, data.Length - offset);
                var result = new byte[take];
                Buffer.BlockCopy(data, (int)offset, result, 0, take);
                return Task.FromResult(result);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSmbFileStore : ISMBFileStore
    {
        public uint MaxReadSize { get; set; } = 65536;

        public uint MaxWriteSize { get; set; } = 65536;

        public NTStatus CreateFileStatus { get; set; } = NTStatus.STATUS_SUCCESS;

        public NTStatus StandardInfoStatus { get; set; } = NTStatus.STATUS_SUCCESS;

        public NTStatus BasicInfoStatus { get; set; } = NTStatus.STATUS_SUCCESS;

        public NTStatus SetFileInfoStatus { get; set; } = NTStatus.STATUS_SUCCESS;

        public NTStatus WriteStatus { get; set; } = NTStatus.STATUS_SUCCESS;

        public NTStatus ReadStatus { get; set; } = NTStatus.STATUS_SUCCESS;

        public NTStatus FlushStatus { get; set; } = NTStatus.STATUS_SUCCESS;

        public NTStatus CloseStatus { get; set; } = NTStatus.STATUS_SUCCESS;

        public bool WriteZeroBytes { get; set; }

        public bool ThrowOnClose { get; set; }

        public bool ThrowOnDisconnect { get; set; }

        public byte[]? ReadData { get; set; }

        public FileStandardInformation StandardInfo { get; set; } = new();

        public FileBasicInformation BasicInfo { get; set; } = new();

        public FileInformation? LastSetFileInfo { get; private set; }

        public List<byte[]> WrittenChunks { get; } = [];

        public int ClosedHandles { get; private set; }

        public NTStatus Disconnect()
        {
            if (ThrowOnDisconnect)
            {
                throw new IOException("disconnect failed");
            }

            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus CreateFile(
            out object handle,
            out FileStatus fileStatus,
            string path,
            AccessMask desiredAccess,
            FileAttributes fileAttributes,
            ShareAccess shareAccess,
            CreateDisposition createDisposition,
            CreateOptions createOptions,
            SecurityContext? securityContext)
        {
            handle = new object();
            fileStatus = FileStatus.FILE_OPENED;
            return CreateFileStatus;
        }

        public NTStatus CloseFile(object handle)
        {
            ClosedHandles++;
            if (ThrowOnClose)
            {
                throw new IOException("close failed");
            }

            return CloseStatus;
        }

        public NTStatus ReadFile(
            out byte[] data,
            object handle,
            long offset,
            int maxCount)
        {
            data = ReadData!;
            return ReadStatus;
        }

        public NTStatus WriteFile(
            out int numberOfBytesWritten,
            object handle,
            long offset,
            byte[] data)
        {
            if (WriteStatus != NTStatus.STATUS_SUCCESS
                || WriteZeroBytes)
            {
                numberOfBytesWritten = 0;
                return WriteStatus;
            }

            WrittenChunks.Add(data);
            numberOfBytesWritten = data.Length;
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus FlushFileBuffers(object handle) => FlushStatus;

        public NTStatus LockFile(
            object handle,
            long byteOffset,
            long length,
            bool exclusiveLock) =>
            NTStatus.STATUS_NOT_IMPLEMENTED;

        public NTStatus UnlockFile(
            object handle,
            long byteOffset,
            long length) =>
            NTStatus.STATUS_NOT_IMPLEMENTED;

        public NTStatus QueryDirectory(
            out List<QueryDirectoryFileInformation> result,
            object handle,
            string fileName,
            FileInformationClass informationClass)
        {
            result = [];
            return NTStatus.STATUS_NOT_IMPLEMENTED;
        }

        public NTStatus GetFileInformation(
            out FileInformation result,
            object handle,
            FileInformationClass informationClass)
        {
            if (informationClass == FileInformationClass.FileStandardInformation)
            {
                result = StandardInfo;
                return StandardInfoStatus;
            }

            result = BasicInfo;
            return BasicInfoStatus;
        }

        public NTStatus SetFileInformation(
            object handle,
            FileInformation information)
        {
            LastSetFileInfo = information;
            return SetFileInfoStatus;
        }

        public NTStatus GetFileSystemInformation(
            out FileSystemInformation result,
            FileSystemInformationClass informationClass)
        {
            result = null!;
            return NTStatus.STATUS_NOT_IMPLEMENTED;
        }

        public NTStatus SetFileSystemInformation(FileSystemInformation information) => NTStatus.STATUS_NOT_IMPLEMENTED;

        public NTStatus GetSecurityInformation(
            out SecurityDescriptor result,
            object handle,
            SecurityInformation securityInformation)
        {
            result = null!;
            return NTStatus.STATUS_NOT_IMPLEMENTED;
        }

        public NTStatus SetSecurityInformation(
            object handle,
            SecurityInformation securityInformation,
            SecurityDescriptor securityDescriptor) =>
            NTStatus.STATUS_NOT_IMPLEMENTED;

        public NTStatus NotifyChange(
            out object ioRequest,
            object handle,
            NotifyChangeFilter completionFilter,
            bool watchTree,
            int outputBufferSize,
            OnNotifyChangeCompleted onNotifyChangeCompleted,
            object context)
        {
            ioRequest = null!;
            return NTStatus.STATUS_NOT_IMPLEMENTED;
        }

        public NTStatus Cancel(object ioRequest) => NTStatus.STATUS_NOT_IMPLEMENTED;

        public NTStatus DeviceIOControl(
            object handle,
            uint ctlCode,
            byte[] input,
            out byte[] output,
            int maxOutputLength)
        {
            output = [];
            return NTStatus.STATUS_NOT_IMPLEMENTED;
        }
    }
}

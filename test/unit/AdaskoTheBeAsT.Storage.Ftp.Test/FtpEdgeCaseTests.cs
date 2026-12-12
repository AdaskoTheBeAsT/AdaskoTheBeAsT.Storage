using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using FluentFTP;
using FluentFTP.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Ftp.Test;

public sealed class FtpEdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static FtpStorageOptions ValidOptions =>
        new()
        {
            Host = "ftp.example.test",
            Username = "uploader",
            Password = "secret",
            Directory = "/incoming",
        };

    [Fact]
    public async Task ServiceCollectionExtensionsOptionsValidationAndSessionLifecycleWorkAsync()
    {
        var services = new ServiceCollection();
        services.AddStorageFtp(_ => new FtpStorageOptions
        {
            StoreName = "ftp-factory",
            Host = "ftp.example.test",
            Username = "u",
            Password = "p",
            Directory = "/incoming",
        });

        await using (var provider = services.BuildServiceProvider(validateScopes: true))
        {
            var resolver = provider.GetRequiredService<IStorageStoreResolver>();
            resolver.ResolveRead("ftp-factory").Should().BeOfType<FtpStorage>();
        }

        var nullServices = new ServiceCollection();
        nullServices.AddStorageFtp(_ => null!);
        await using (var nullProvider = nullServices.BuildServiceProvider())
        {
            var act = () => nullProvider.GetRequiredService<IStorageStoreResolver>();
            act.Should().Throw<InvalidOperationException>();
        }

        Action badPortLow = () => _ = new FtpStorage(
            new FtpStorageOptions
            {
                Host = "h",
                Port = 0,
                Username = "u",
                Password = "p",
                Directory = "/incoming",
            });
        badPortLow.Should().Throw<ArgumentOutOfRangeException>();

        Action badPortHigh = () => _ = new FtpStorage(
            new FtpStorageOptions
            {
                Host = "h",
                Port = 65536,
                Username = "u",
                Password = "p",
                Directory = "/incoming",
            });
        badPortHigh.Should().Throw<ArgumentOutOfRangeException>();

        Action badTimeout = () => _ = new FtpStorage(
            new FtpStorageOptions
            {
                Host = "h",
                Username = "u",
                Password = "p",
                Directory = "/incoming",
                ConnectTimeout = TimeSpan.Zero,
            });
        badTimeout.Should().Throw<ArgumentOutOfRangeException>();

        Action emptyFingerprint = () => _ = FtpStorage.ParseFingerprint("   ");
        emptyFingerprint.Should().Throw<ArgumentException>();

        var hash = SHA256.HashData("ftp-cert"u8);
        await using var session = new FluentFtpStorageSession(ValidOptions, hash);
        session.Should().NotBeNull();
    }

    [Fact]
    public async Task MetadataSizeFallbackAndExceptionMappingCoverAllBranchesAsync()
    {
        // GetFileSize returns -1 but FileExists returns true => length 0
        var zeroStorage = new FtpStorage(
            ValidOptions,
            () => new FaultySession
            {
                FileSizeResult = -1,
                FileExistsResult = true,
            });
        var meta = await zeroStorage.GetMetadataAsync("empty.bin", Token);
        meta.Length.Should().Be(0);

        // Unauthorized via AuthenticationException on GetMetadata
        var authStorage = new FtpStorage(
            ValidOptions,
            () => new FaultySession
            {
                ConnectException = new AuthenticationException("TLS auth failed."),
            });
        Func<Task> authAct = async () => await authStorage.GetMetadataAsync("doc.txt", Token);
        (await authAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unauthorized);

        // Unauthorized via FtpAuthenticationException on Delete
        var ftpAuthStorage = new FtpStorage(
            ValidOptions,
            () => new FaultySession
            {
                ConnectException = new FtpAuthenticationException("530", "Login incorrect"),
            });
        Func<Task> deleteAuthAct =
            async () => await ftpAuthStorage.DeleteAsync(new StorageWriteReceipt("doc.txt"), Token);
        (await deleteAuthAct.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.Unauthorized);

        // Unavailable via TimeoutException on OpenRead + swallowing dispose exception
        var timeoutStorage = new FtpStorage(
            ValidOptions,
            () => new FaultySession
            {
                ConnectException = new TimeoutException("timed out"),
                DisposeThrows = true,
            });
        Func<Task> readTimeoutAct = async () =>
        {
            await using var _ = await timeoutStorage.OpenReadAsync(new StorageReadRequest("doc.txt"), Token);
        };
        (await readTimeoutAct.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.Unavailable);

        // SocketException on Write before partial created => Unavailable
        var socketStorage = new FtpStorage(
            ValidOptions,
            () => new FaultySession
            {
                ConnectException = new SocketException((int)SocketError.ConnectionRefused),
            });
        await using var data = new MemoryStream("abc"u8.ToArray());
        Func<Task> writeSocketAct = async () => await socketStorage.WriteAsync(
            new StorageWriteRequest("doc.txt", "text/plain", 3),
            data,
            Token);
        (await writeSocketAct.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.Unavailable);

        // IOException after partial upload triggers cleanup and maps to IoFailure
        var deletedPartial = false;
        var sessionCount = 0;
        var ioFailStorage = new FtpStorage(
            ValidOptions,
            () => ++sessionCount == 1
                ? new FaultySession
                {
                    CompleteWriteException = new IOException("transfer failed"),
                }
                : new FaultySession
                {
                    OnDelete = _ => deletedPartial = true,
                });
        data.Position = 0;
        Func<Task> writeIoAct = async () => await ioFailStorage.WriteAsync(
            new StorageWriteRequest("doc.txt", "text/plain", 3),
            data,
            Token);
        (await writeIoAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
        deletedPartial.Should().BeTrue();
    }

    private sealed class FaultySession : IFtpStorageSession
    {
        public Exception? ConnectException { get; init; }

        public Exception? CompleteWriteException { get; init; }

        public long FileSizeResult { get; init; } = 10;

        public bool FileExistsResult { get; init; }

        public bool DisposeThrows { get; init; }

        public Action<string>? OnDelete { get; init; }

        public Task ConnectAsync(CancellationToken token) =>
            ConnectException is not null ? Task.FromException(ConnectException) : Task.CompletedTask;

        public Task<bool> FileExistsAsync(
            string path,
            CancellationToken token) =>
            Task.FromResult(FileExistsResult);

        public Task EnsureDirectoryAsync(
            string directoryPath,
            CancellationToken token) =>
            Task.CompletedTask;

        public Task<long> GetFileSizeAsync(
            string path,
            CancellationToken token) =>
            Task.FromResult(FileSizeResult);

        public Task<DateTimeOffset?> GetModifiedTimeAsync(
            string path,
            CancellationToken token) =>
            Task.FromResult<DateTimeOffset?>(null);

        public Task<Stream> OpenWriteAsync(
            string path,
            CancellationToken token) =>
            Task.FromResult<Stream>(new MemoryStream());

        public Task<Stream> OpenReadAsync(
            string path,
            long restartPosition,
            long fileSize,
            CancellationToken token) =>
            Task.FromResult<Stream>(new MemoryStream());

        public Task CompleteWriteAsync(CancellationToken token) =>
            CompleteWriteException is not null ? Task.FromException(CompleteWriteException) : Task.CompletedTask;

        public Task<bool> RenameAsync(
            string sourcePath,
            string destinationPath,
            bool overwrite,
            CancellationToken token) =>
            Task.FromResult(true);

        public Task DeleteIfExistsAsync(
            string path,
            CancellationToken token)
        {
            OnDelete?.Invoke(path);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (DisposeThrows)
            {
                throw new IOException("dispose failed");
            }

            return ValueTask.CompletedTask;
        }
    }
}

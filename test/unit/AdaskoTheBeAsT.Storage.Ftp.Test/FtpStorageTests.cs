using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using FluentFTP;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Ftp.Test;

public sealed class FtpStorageTests
{
    private static readonly string GuidKey =
        new Guid(0x11111111, 0x2222, 0x3333, 0x44, 0x44, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55).ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static FtpStorageOptions DefaultOptions =>
        new()
        {
            Host = "ftp.example.test",
            Username = "uploader",
            Password = "secret",
            Directory = "/incoming",
        };

    [Fact]
    public async Task WritePartialReportsProgressRenamesAtomicallyAndDeletesIdempotentlyAsync()
    {
        var fs = new InMemoryFtpServer();
        var storage = new FtpStorage(DefaultOptions, () => new FakeSession(fs));

        var payload = new byte[140_000];
        Random.Shared.NextBytes(payload);
        await using var stream = new MemoryStream(payload);
        var progress = new RecordingProgress();

        var receipt = await storage.WriteAsync(
            new StorageWriteRequest("reports/" + GuidKey, "application/octet-stream", payload.Length),
            stream,
            progress,
            Token);

        storage.StoreName.Should().Be("ftp");
        storage.ProviderName.Should().Be(nameof(Ftp));
        receipt.Id.Should().Be("reports/" + GuidKey);
        fs.Files.Should().ContainKey($"/incoming/reports/{GuidKey}");
        fs.Files[$"/incoming/reports/{GuidKey}"].Should().Equal(payload);
        fs.Files.Keys.Should().NotContain(k => k.EndsWith(".partial", StringComparison.Ordinal));
        progress.Counts.Should().NotBeEmpty();
        progress.Counts[^1].Should().Be(payload.Length);

        var metadata = await storage.GetMetadataAsync(receipt.Id, Token);
        metadata.Length.Should().Be(payload.Length);
        metadata.LastModified.Should().Be(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));

        await storage.DeleteAsync(receipt, Token);
        fs.Files.Should().NotContainKey($"/incoming/reports/{GuidKey}");

        await storage.DeleteAsync(receipt, Token);
    }

    [Fact]
    public async Task WriteRejectsExistingUnlessOverwriteAndCleansPartialOnRaceCollisionAsync()
    {
        var fs = new InMemoryFtpServer();
        fs.Files[$"/incoming/{GuidKey}"] = [1, 2, 3];
        var storage = new FtpStorage(DefaultOptions, () => new FakeSession(fs));

        await using var duplicate = new MemoryStream([9, 9, 9]);
        var act = async () => await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "application/octet-stream", 3),
            duplicate,
            Token);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);
        fs.Files[$"/incoming/{GuidKey}"].Should().Equal(1, 2, 3);

        duplicate.Position = 0;
        await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "application/octet-stream", 3, Overwrite: true),
            duplicate,
            Token);
        fs.Files[$"/incoming/{GuidKey}"].Should().Equal(9, 9, 9);

        var raceKey = Guid.NewGuid().ToString("N");
        var raceServer = new InMemoryFtpServer
        {
            FailRenameCollision = true,
        };
        var raceStorage = new FtpStorage(DefaultOptions, () => new FakeSession(raceServer));
        await using var data = new MemoryStream("abc"u8.ToArray());
        var raceAct = async () => await raceStorage.WriteAsync(
            new StorageWriteRequest(raceKey, "text/plain", 3),
            data,
            Token);
        (await raceAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);
        raceServer.Files.Keys.Should().NotContain(k => k.EndsWith(".partial", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsPlaintextByDefaultAllowsOptInAndValidatesFingerprints()
    {
        Action plaintextBlocked = () => _ = new FtpStorage(
            new FtpStorageOptions
            {
                Host = "ftp.example.test",
                Username = "u",
                Password = "p",
                Directory = "/incoming",
                EncryptionMode = FtpEncryptionMode.None,
            });
        plaintextBlocked.Should().Throw<ArgumentException>();

        Action plaintextAllowed = () => _ = new FtpStorage(
            new FtpStorageOptions
            {
                Host = "ftp.example.test",
                Username = "u",
                Password = "p",
                Directory = "/incoming",
                EncryptionMode = FtpEncryptionMode.None,
                AllowInsecurePlaintext = true,
            });
        plaintextAllowed.Should().NotThrow();

        var hash = SHA256.HashData("cert"u8);
        FtpStorage.ParseFingerprint("SHA256:" + Convert.ToBase64String(hash).TrimEnd('=')).Should().Equal(hash);
        FtpStorage.ParseFingerprint(Convert.ToHexString(hash)).Should().Equal(hash);
        FtpStorage.ParseFingerprint(string.Join(':', hash.Select(b => b.ToString("X2", CultureInfo.InvariantCulture))))
            .Should()
            .Equal(hash);

        Action badDir = () => _ = new FtpStorage(
            new FtpStorageOptions
            {
                Host = "ftp.example.test",
                Username = "u",
                Password = "p",
                Directory = "relative/path",
            });
        badDir.Should().Throw<ArgumentException>();

        Action badPin = () => _ = new FtpStorage(
            new FtpStorageOptions
            {
                Host = "ftp.example.test",
                Username = "u",
                Password = "p",
                Directory = "/incoming",
                CertificateSha256 = "AAAA",
            });
        badPin.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task ReadStreamsFullFileByteRangesAndMapsErrorsAsync()
    {
        var fs = new InMemoryFtpServer();
        var storage = new FtpStorage(DefaultOptions, () => new FakeSession(fs));

        var payload = "0123456789abcdefghijklmnopqrstuvwxyz"u8.ToArray();
        await using var src = new MemoryStream(payload);
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "text/plain", payload.Length),
            src,
            Token);

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest(receipt.Id), Token))
        {
            full.Length.Should().Be(payload.Length);
            full.SupportsRange.Should().BeTrue();
            full.ContentRange.Should().BeNull();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var partial = await storage.OpenReadAsync(
                         new StorageReadRequest(receipt.Id, new StorageByteRange(10, 19)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.Length.Should().Be(10);
            partial.ContentRange.Should().Be(new StorageContentRange(10, 19, payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload[10..20]);
        }

        var missing = async () =>
            await storage.OpenReadAsync(new StorageReadRequest(Guid.NewGuid().ToString("N")), Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        var badRange = async () => await storage.OpenReadAsync(
            new StorageReadRequest(receipt.Id, new StorageByteRange(999)),
            Token);
        (await badRange.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.RangeNotSatisfiable);

        var ifMatch = async () =>
            await storage.OpenReadAsync(new StorageReadRequest(receipt.Id, IfMatch: "\"v1\""), Token);
        (await ifMatch.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);
    }

    [Fact]
    public void AddStorageFtpRegistersUnifiedStoreInResolver()
    {
        var services = new ServiceCollection();
        services.AddStorageFtp(
            new FtpStorageOptions
            {
                StoreName = "ftps-primary",
                Host = "ftp.example.test",
                Username = "uploader",
                Password = "secret",
                Directory = "/incoming",
            });

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();

        resolver.ResolveRead("ftps-primary").Should().BeOfType<FtpStorage>();
        resolver.ResolveWrite("ftps-primary").Should().BeOfType<FtpStorage>();
    }

    private sealed class InMemoryFtpServer
    {
        public Dictionary<string, byte[]> Files { get; } = [with(StringComparer.Ordinal)];

        public bool FailRenameCollision { get; init; }
    }

    private sealed class FakeSession(InMemoryFtpServer server) : IFtpStorageSession
    {
        private bool _connected;
        private string? _pendingPath;
        private MemoryStream? _pendingStream;

        public Task ConnectAsync(CancellationToken token)
        {
            _connected = true;
            return Task.CompletedTask;
        }

        public Task<bool> FileExistsAsync(
            string path,
            CancellationToken token)
        {
            EnsureConnected();
            return Task.FromResult(server.Files.ContainsKey(path));
        }

        public Task EnsureDirectoryAsync(
            string directoryPath,
            CancellationToken token)
        {
            EnsureConnected();
            return Task.CompletedTask;
        }

        public Task<long> GetFileSizeAsync(
            string path,
            CancellationToken token)
        {
            EnsureConnected();
            return Task.FromResult(server.Files.TryGetValue(path, out var bytes) ? (long)bytes.Length : -1L);
        }

        public Task<DateTimeOffset?> GetModifiedTimeAsync(
            string path,
            CancellationToken token)
        {
            EnsureConnected();
            return Task.FromResult<DateTimeOffset?>(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        }

        public async Task<Stream> OpenWriteAsync(
            string path,
            CancellationToken token)
        {
            EnsureConnected();
            _pendingPath = path;
            if (_pendingStream is not null)
            {
                await _pendingStream.DisposeAsync();
            }

            _pendingStream = new MemoryStream();
            return new CommitOnDisposeStream(_pendingStream, () => server.Files[path] = _pendingStream.ToArray());
        }

        public Task<Stream> OpenReadAsync(
            string path,
            long restartPosition,
            long fileSize,
            CancellationToken token)
        {
            EnsureConnected();
            if (!server.Files.TryGetValue(path, out var bytes))
            {
                throw new FileNotFoundException("Not found.", path);
            }

            var stream = new MemoryStream(bytes, writable: false)
            {
                Position = restartPosition,
            };
            return Task.FromResult<Stream>(stream);
        }

        public Task CompleteWriteAsync(CancellationToken token)
        {
            EnsureConnected();
            _pendingPath.Should().NotBeNull();
            return Task.CompletedTask;
        }

        public Task<bool> RenameAsync(
            string sourcePath,
            string destinationPath,
            bool overwrite,
            CancellationToken token)
        {
            EnsureConnected();
            if (server.FailRenameCollision
                || (!overwrite && server.Files.ContainsKey(destinationPath)))
            {
                return Task.FromResult(false);
            }

            if (!server.Files.Remove(sourcePath, out var bytes))
            {
                throw new IOException("Missing partial file.");
            }

            server.Files[destinationPath] = bytes;
            return Task.FromResult(true);
        }

        public Task DeleteIfExistsAsync(
            string path,
            CancellationToken token)
        {
            EnsureConnected();
            server.Files.Remove(path);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() =>
            _pendingStream is not null
                ? _pendingStream.DisposeAsync()
                : ValueTask.CompletedTask;

        private void EnsureConnected()
        {
            if (!_connected)
            {
                throw new InvalidOperationException("Not connected.");
            }
        }
    }

    private sealed class CommitOnDisposeStream(
        MemoryStream inner,
        Action onClose) : Stream
    {
        private readonly Action _onClose = onClose;
        private bool _closed;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();

        public override long Seek(
            long offset,
            SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(
            byte[] buffer,
            int offset,
            int count) =>
            inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                _closed = true;
                _onClose?.Invoke();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class RecordingProgress : IProgress<long>
    {
        public List<long> Counts { get; } = [];

        public void Report(long value) => Counts.Add(value);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Smb.Test;

public sealed class SmbStorageTests
{
    private static readonly string GuidKey =
        new Guid(0x11111111, 0x2222, 0x3333, 0x44, 0x44, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55).ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SmbStorageOptions DefaultOptions =>
        new()
        {
            Host = "fileserver.example.test",
            ShareName = "uploads",
            Directory = "2026/incoming",
            Username = "uploader",
            Password = "secret",
            EnsureDirectoryExists = true,
        };

    [Fact]
    public async Task WriteCreatesDirectoriesReportsProgressRenamesAtomicallyGetsMetadataAndDeletesAsync()
    {
        var server = new InMemorySmbShare();
        var storage = new SmbStorage(DefaultOptions, () => new FakeSession(server));

        storage.StoreName.Should().Be("smb");
        storage.ProviderName.Should().Be(nameof(Smb));

        var payload = new byte[150_000];
        Random.Shared.NextBytes(payload);
        await using var stream = new MemoryStream(payload);
        var progress = new RecordingProgress();

        const string key = "reports/2026/doc.bin";
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(key, "application/octet-stream", payload.Length),
            stream,
            progress,
            Token);

        receipt.Id.Should().Be(key);
        server.Directories.Should()
            .Contain(["2026", "2026\\incoming", "2026\\incoming\\reports", "2026\\incoming\\reports\\2026"]);
        server.Files.Should().ContainKey("2026\\incoming\\reports\\2026\\doc.bin");
        server.Files["2026\\incoming\\reports\\2026\\doc.bin"].Should().Equal(payload);
        server.Files.Keys.Should().NotContain(k => k.EndsWith(".partial", StringComparison.Ordinal));
        progress.Counts.Should().HaveCountGreaterThan(1);
        progress.Counts[^1].Should().Be(payload.Length);

        var metadata = await storage.GetMetadataAsync(key, Token);
        metadata.StoreName.Should().Be("smb");
        metadata.ObjectKey.Should().Be(key);
        metadata.Length.Should().Be(payload.Length);
        metadata.LastModified.Should().NotBeNull();

        await storage.DeleteAsync(receipt, Token);
        server.Files.Should().NotContainKey("2026\\incoming\\reports\\2026\\doc.bin");
        await storage.DeleteAsync(receipt, Token); // idempotent
    }

    [Fact]
    public async Task CollisionDuringRenameCleansUpPartialAndMapsAlreadyExistsWhileOverwriteSucceedsAsync()
    {
        var server = new InMemorySmbShare();
        server.Files[$"2026\\incoming\\{GuidKey}"] = [1, 2, 3, 4];
        var storage = new SmbStorage(DefaultOptions, () => new FakeSession(server));

        await using var duplicate = new MemoryStream([9, 9, 9]);
        var act = async () => await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "application/octet-stream", 3, Overwrite: false),
            duplicate,
            Token);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);
        server.Files[$"2026\\incoming\\{GuidKey}"].Should().Equal(1, 2, 3, 4);
        server.Files.Keys.Should().NotContain(k => k.EndsWith(".partial", StringComparison.Ordinal));

        duplicate.Position = 0;
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "application/octet-stream", 3, Overwrite: true),
            duplicate,
            Token);
        receipt.Id.Should().Be(GuidKey);
        server.Files[$"2026\\incoming\\{GuidKey}"].Should().Equal(9, 9, 9);
    }

    [Fact]
    public void RejectsInvalidShareNamesAndTraversalDirectories()
    {
        Action badShare = () => _ = new SmbStorage(
            new SmbStorageOptions
            {
                Host = "srv",
                ShareName = "bad/share",
                Username = "u",
                Password = "p",
            });
        badShare.Should().Throw<ArgumentException>();

        Action traversal = () => _ = new SmbStorage(
            new SmbStorageOptions
            {
                Host = "srv",
                ShareName = "uploads",
                Directory = "incoming/../secret",
                Username = "u",
                Password = "p",
            });
        traversal.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AddStorageSmbRegistersStoreAndResolvesViaStoreResolver()
    {
        var services = new ServiceCollection();
        services.AddStorageSmb(
            new SmbStorageOptions
            {
                StoreName = "nas-primary",
                Host = "fileserver.example.test",
                ShareName = "uploads",
                Username = "uploader",
                Password = "secret",
            });

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        var read = resolver.ResolveRead("nas-primary");
        var write = resolver.ResolveWrite("nas-primary");

        read.Should().BeOfType<SmbStorage>();
        write.Should().BeSameAs(read);
        read.StoreName.Should().Be("nas-primary");
        read.ProviderName.Should().Be(nameof(Smb));
    }

    [Fact]
    public async Task OpenReadStreamsFullFileByteRangesAndMapsErrorsAsync()
    {
        var server = new InMemorySmbShare();
        var storage = new SmbStorage(DefaultOptions, () => new FakeSession(server));

        var payload = new byte[140_000];
        Random.Shared.NextBytes(payload);
        await using var src = new MemoryStream(payload);
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "application/octet-stream", payload.Length),
            src,
            Token);

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest(receipt.Id), Token))
        {
            full.Length.Should().Be(payload.Length);
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var partial = await storage.OpenReadAsync(
                         new StorageReadRequest(receipt.Id, new StorageByteRange(500, 1499)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.Length.Should().Be(1000);
            partial.ContentRange.Should().Be(new StorageContentRange(500, 1499, payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload[500..1500]);
        }

        var missing = async () =>
            await storage.OpenReadAsync(new StorageReadRequest(Guid.NewGuid().ToString("N")), Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        var missingMeta = async () => await storage.GetMetadataAsync(Guid.NewGuid().ToString("N"), Token);
        (await missingMeta.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        var badRange = async () => await storage.OpenReadAsync(
            new StorageReadRequest(receipt.Id, new StorageByteRange(payload.Length)),
            Token);
        (await badRange.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.RangeNotSatisfiable);

        var ifMatch = async () =>
            await storage.OpenReadAsync(new StorageReadRequest(receipt.Id, IfMatch: "\"v1\""), Token);
        (await ifMatch.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);
    }

    private sealed class InMemorySmbShare
    {
        public HashSet<string> Directories { get; } = [with(StringComparer.OrdinalIgnoreCase)];

        public Dictionary<string, byte[]> Files { get; } = [with(StringComparer.OrdinalIgnoreCase)];
    }

    private sealed class FakeSession(InMemorySmbShare share) : ISmbStorageSession
    {
        private bool _connected;

        public Task ConnectAsync(CancellationToken token)
        {
            _connected = true;
            return Task.CompletedTask;
        }

        public Task EnsureDirectoryAsync(
            string relativePath,
            CancellationToken token)
        {
            EnsureConnected();
            share.Directories.Add(relativePath);
            return Task.CompletedTask;
        }

        public Task<ISmbOpenFile> CreateNewFileAsync(
            string relativePath,
            CancellationToken token)
        {
            EnsureConnected();
            if (share.Files.ContainsKey(relativePath))
            {
                throw new StorageException(StorageError.AlreadyExists, "File already exists.", storeName: "smb");
            }

            share.Files[relativePath] = [];
            return Task.FromResult<ISmbOpenFile>(new FakeOpenFile(share, relativePath));
        }

        public Task<ISmbReadFile?> OpenReadFileAsync(
            string relativePath,
            CancellationToken token)
        {
            EnsureConnected();
            return Task.FromResult<ISmbReadFile?>(
                share.Files.TryGetValue(relativePath, out var data)
                    ? new FakeReadFile(data)
                    : null);
        }

        public Task DeleteIfExistsAsync(
            string relativePath,
            CancellationToken token)
        {
            EnsureConnected();
            share.Files.Remove(relativePath);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void EnsureConnected()
        {
            if (!_connected)
            {
                throw new InvalidOperationException("Not connected.");
            }
        }
    }

    private sealed class FakeReadFile(byte[] data) : ISmbReadFile
    {
        public long Length => data.Length;

        public DateTimeOffset? LastModified => new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);

        public uint MaxReadSize => 65536;

        public Task<byte[]> ReadAsync(
            long offset,
            int maxBytes,
            CancellationToken token)
        {
            if (offset >= data.Length)
            {
                return Task.FromResult<byte[]>([]);
            }

            var count = (int)Math.Min(maxBytes, data.Length - offset);
            var slice = new byte[count];
            Buffer.BlockCopy(data, (int)offset, slice, 0, count);
            return Task.FromResult(slice);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeOpenFile(
        InMemorySmbShare share,
        string path) : ISmbOpenFile
    {
        private readonly MemoryStream _buffer = new();
        private string _currentPath = path;

        public uint MaxWriteSize => 65536;

        public async Task WriteAsync(
            long offset,
            ArraySegment<byte> chunk,
            CancellationToken token)
        {
            _buffer.Position = offset;
            await _buffer.WriteAsync(chunk.AsMemory(), token);
            share.Files[_currentPath] = _buffer.ToArray();
        }

        public Task FlushAsync(CancellationToken token) => Task.CompletedTask;

        public Task RenameAsync(
            string destinationRelativePath,
            bool overwrite,
            CancellationToken token)
        {
            if (!overwrite
                && share.Files.ContainsKey(destinationRelativePath))
            {
                throw new StorageException(
                    StorageError.AlreadyExists,
                    $"Destination '{destinationRelativePath}' already exists.",
                    storeName: "smb");
            }

            share.Files.Remove(_currentPath);
            _currentPath = destinationRelativePath;
            share.Files[_currentPath] = _buffer.ToArray();
            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken token) => Task.CompletedTask;

        public ValueTask DisposeAsync() => _buffer.DisposeAsync();
    }

    private sealed class RecordingProgress : IProgress<long>
    {
        public List<long> Counts { get; } = [];

        public void Report(long value) => Counts.Add(value);
    }
}

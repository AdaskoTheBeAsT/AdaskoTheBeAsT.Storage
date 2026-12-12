using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Renci.SshNet;
using Reqnroll;
using Testcontainers.Sftp;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Sftp.IntegrationTest;

[Binding]
public sealed class SftpStorageSteps : IAsyncDisposable
{
    private const string Username = "uploader";
    private const string Password = "sftp-test-pass";
    private const string RemoteDirectory = "/upload";

    private SftpContainer? _container;
    private PasswordConnectionInfo? _connection;
    private string _host = string.Empty;
    private int _port;
    private string _hostKeySha256 = string.Empty;
    private SftpStorage? _storage;
    private byte[] _payload = [];
    private string _objectKey = string.Empty;
    private StorageWriteReceipt? _receipt;
    private List<long> _progress = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a running SFTP container with a pinned host key")]
    public async Task GivenRunningSftpContainerAsync()
    {
        _container = new SftpBuilder("atmoz/sftp:alpine")
            .WithUsername(Username)
            .WithPassword(Password)
            .WithCommand($"{Username}:{Password}:::upload")
            .Build();
        await _container.StartAsync(Token);

        _host = _container.Hostname;
        _port = _container.GetMappedPublicPort(SftpBuilder.SftpPort);
        _connection?.Dispose();
        _connection = new PasswordConnectionInfo(_host, _port, Username, Password);
        _hostKeySha256 = await ProbeHostKeySha256Async();
        _storage = new SftpStorage(
            new SftpStorageOptions
            {
                Connection = _connection,
                Directory = RemoteDirectory,
                HostKeySha256 = _hostKeySha256,
            });
    }

    [When("I write a {int} byte payload to SFTP")]
    public async Task WhenWritePayloadAsync(int length)
    {
        _payload = new byte[length];
        Random.Shared.NextBytes(_payload);
        _objectKey = Guid.NewGuid().ToString("N");

        await using var source = new MemoryStream(_payload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", _payload.Length),
            source,
            Token);
    }

    [When("I write a multi-chunk {int} byte payload to SFTP with progress")]
    public async Task WhenWriteMultiChunkPayloadAsync(int length)
    {
        _payload = new byte[length];
        Random.Shared.NextBytes(_payload);
        _objectKey = Guid.NewGuid().ToString("N");
        _progress = [];

        await using var source = new MemoryStream(_payload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", _payload.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [Then("SFTP metadata full read and byte-range read match the payload")]
    public async Task ThenMetadataAndReadsMatchAsync()
    {
        var metadata = await _storage!.GetMetadataAsync(_receipt!.Id, Token);
        metadata.Length.Should().Be(_payload.Length);

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(_receipt.Id), Token))
        {
            full.Length.Should().Be(_payload.Length);
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(_receipt.Id, new StorageByteRange(1000, 2499)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.Length.Should().Be(1500);
            partial.ContentRange.Should().Be(new StorageContentRange(1000, 2499, _payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload[1000..2500]);
        }
    }

    [Then("SFTP returns NotFound for missing keys and RangeNotSatisfiable for out-of-range reads")]
    public async Task ThenErrorsAreMappedAsync()
    {
        var oob = async () => await _storage!.OpenReadAsync(
            new StorageReadRequest(_receipt!.Id, new StorageByteRange(_payload.Length + 10)),
            Token);
        (await oob.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.RangeNotSatisfiable);

        var missing = async () => await _storage!.OpenReadAsync(
            new StorageReadRequest(Guid.NewGuid().ToString("N")),
            Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    [Then("deleting the SFTP object twice is idempotent")]
    public async Task ThenDeleteTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        var missing = async () => await _storage.GetMetadataAsync(_receipt!.Id, Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    [Then("SFTP progress reported completion duplicate write is rejected and no partial files remain")]
    public async Task ThenProgressDuplicateAndCleanupVerifiedAsync()
    {
        _progress.Should().NotBeEmpty();
        _progress[^1].Should().Be(_payload.Length);

        await using var duplicate = new MemoryStream(new byte[_payload.Length]);
        var storeAgain = async () => await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", _payload.Length),
            duplicate,
            Token);
        (await storeAgain.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);

        using var verify = CreateTrustedClient();
        await verify.ConnectAsync(Token);
        var entries = new List<string>();
        await foreach (var entry in verify.ListDirectoryAsync(RemoteDirectory, Token))
        {
            entries.Add(entry.Name);
        }

        entries.Should().NotContain(name => name.Contains(".partial", StringComparison.Ordinal));
        await _storage!.DeleteAsync(_receipt!, Token);
    }

    [Then("writing to SFTP with a mismatched host-key fingerprint fails")]
    public async Task ThenMismatchedHostKeyFailsAsync()
    {
        var wrongFingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=');
        var storage = new SftpStorage(
            new SftpStorageOptions
            {
                Connection = _connection!,
                Directory = RemoteDirectory,
                HostKeySha256 = wrongFingerprint,
            });

        await using var source = new MemoryStream("test"u8.ToArray());
        var store = async () => await storage.WriteAsync(
            new StorageWriteRequest(Guid.NewGuid().ToString("N"), "text/plain", 4),
            source,
            Token);
        (await store.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);
    }

    public async ValueTask DisposeAsync()
    {
        _connection?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private async Task<string> ProbeHostKeySha256Async()
    {
        string? fingerprint = null;
        using var client = new SftpClient(_connection!);
        client.HostKeyReceived += (
            _,
            e) =>
        {
            fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
            e.CanTrust = true;
        };
        await client.ConnectAsync(Token);
        client.Disconnect();
        return fingerprint ?? throw new InvalidOperationException("Failed to obtain SFTP server host key fingerprint.");
    }

    private SftpClient CreateTrustedClient()
    {
        var client = new SftpClient(_connection!);
        client.HostKeyReceived += (
            _,
            e) =>
        {
            var actual = "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
            e.CanTrust = string.Equals(actual, _hostKeySha256, StringComparison.Ordinal);
        };
        return client;
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        private readonly Action<long> _onReport = onReport;

        public void Report(long value) => _onReport?.Invoke(value);
    }
}

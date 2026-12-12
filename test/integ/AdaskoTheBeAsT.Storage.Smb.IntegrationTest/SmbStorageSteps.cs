using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Reqnroll;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Smb.IntegrationTest;

[Binding]
public sealed class SmbStorageSteps : IAsyncDisposable
{
    private const string ShareName = "uploads";
    private const string Username = "uploader";
    private const string Password = "smb-test-pass";

    private IContainer? _container;
    private SmbStorage? _storage;
    private byte[] _payload = [];
    private string _objectKey = string.Empty;
    private StorageWriteReceipt? _receipt;
    private List<long> _progress = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a running SMB container")]
    public async Task GivenRunningSmbContainerAsync()
    {
        _container = new ContainerBuilder("dperson/samba:latest")
            .WithCommand("-p", "-u", $"{Username};{Password}", "-s", $"{ShareName};/mount;yes;no;no;{Username}")
            .WithPortBinding(445, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(445))
            .Build();

        await _container.StartAsync(Token);

        _storage = new SmbStorage(
            new SmbStorageOptions
            {
                Host = _container.Hostname,
                Port = _container.GetMappedPublicPort(445),
                ShareName = ShareName,
                Directory = "integ",
                Username = Username,
                Password = Password,
                EnsureDirectoryExists = true,
            });
    }

    [When("I write a {int} byte payload to SMB with progress")]
    public async Task WhenWritePayloadWithProgressAsync(int length)
    {
        _payload = new byte[length];
        Random.Shared.NextBytes(_payload);
        _objectKey = $"batch/{Guid.NewGuid():N}.bin";
        _progress = [];

        await using var source = new MemoryStream(_payload, writable: false);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", _payload.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);

        _progress.Should().NotBeEmpty();
        _progress[^1].Should().Be(_payload.Length);
    }

    [Then("SMB metadata full read and byte-range read match the payload")]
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

    [Then("SMB returns NotFound for missing keys and RangeNotSatisfiable for out-of-range reads")]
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

    [Then("deleting the SMB object twice is idempotent")]
    public async Task ThenDeleteTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        var missing = async () => await _storage.GetMetadataAsync(_receipt!.Id, Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    [Then("duplicate SMB write without overwrite throws AlreadyExists and overwrite succeeds")]
    public async Task ThenDuplicateAndOverwriteVerifiedAsync()
    {
        var replacement = new byte[128];
        Random.Shared.NextBytes(replacement);

        await using var duplicate = new MemoryStream(replacement, writable: false);
        var dup = async () => await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", replacement.Length, Overwrite: false),
            duplicate,
            Token);
        (await dup.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);

        duplicate.Position = 0;
        var updated = await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", replacement.Length, Overwrite: true),
            duplicate,
            Token);
        updated.Id.Should().Be(_objectKey);

        await _storage.DeleteAsync(updated, Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        public void Report(long value) => onReport?.Invoke(value);
    }
}

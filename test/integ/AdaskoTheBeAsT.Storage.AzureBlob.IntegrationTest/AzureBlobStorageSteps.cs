using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Azure.Storage.Blobs;
using Reqnroll;
using Testcontainers.Azurite;
using Xunit;

namespace AdaskoTheBeAsT.Storage.AzureBlob.IntegrationTest;

[Binding]
public sealed class AzureBlobStorageSteps : IAsyncDisposable
{
    private AzuriteContainer? _container;
    private AzureBlobStorage? _store;
    private StorageWriteReceipt? _lastReceipt;

    [Given("a running Azurite blob container store")]
    public async Task GivenARunningAzuriteBlobContainerStoreAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        _container = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:3.35.0").Build();
        await _container.StartAsync(ct);

        var serviceClient = new BlobServiceClient(
            _container.GetConnectionString(),
            new BlobClientOptions(BlobClientOptions.ServiceVersion.V2025_05_05));
        var containerClient = serviceClient.GetBlobContainerClient($"storage-{Guid.NewGuid():N}");
        await containerClient.CreateIfNotExistsAsync(cancellationToken: ct);
        _store = new AzureBlobStorage("azurite", containerClient, useBlobVersioning: false);
    }

    [When("I upload blob {string} with content {string}")]
    public async Task WhenIUploadBlobWithContentAsync(
        string key,
        string content)
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = Encoding.UTF8.GetBytes(content);
        await using var stream = new MemoryStream(bytes);
        _lastReceipt = await _store!.WriteAsync(new StorageWriteRequest(key, "text/plain", bytes.Length), stream, ct);
    }

    [Then("downloading blob {string} bytes {long} to {long} should return {string}")]
    public async Task ThenDownloadingBlobBytesShouldReturnAsync(
        string key,
        long from,
        long to,
        string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var result = await _store!.OpenReadAsync(
            new StorageReadRequest(key, new StorageByteRange(from, to), _lastReceipt?.Version),
            ct);
        result.IsPartial.Should().BeTrue();
        using var reader = new StreamReader(result.Content, Encoding.UTF8);
        (await reader.ReadToEndAsync(ct)).Should().Be(expected);
    }

    [Then("copying blob {string} to {string} should succeed")]
    public async Task ThenCopyingBlobShouldSucceedAsync(
        string sourceKey,
        string destKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var copy = await _store!.CopyAsync(sourceKey, destKey, overwrite: false, cancellationToken: ct);
        copy.Id.Should().Be(destKey);
    }

    [Then("generating a presigned upload URL for {string} should return a PUT URI")]
    public async Task ThenGeneratingPresignedUploadUrlShouldReturnPutUriAsync(string key)
    {
        var ct = TestContext.Current.CancellationToken;
        var target = await _store!.CreatePresignedUploadAsync(
            new PresignedUploadRequest(key, TimeSpan.FromMinutes(5), "text/plain"),
            ct);
        target.HttpMethod.Should().Be("PUT");
        target.UploadUri.Should().NotBeNull();
    }

    [Then("deleting blob {string} should remove it")]
    public async Task ThenDeletingBlobShouldRemoveItAsync(string key)
    {
        var ct = TestContext.Current.CancellationToken;
        await _store!.DeleteAsync(_lastReceipt ?? new StorageWriteReceipt(key), ct);
        var act = () => _store.GetMetadataAsync(key, ct);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

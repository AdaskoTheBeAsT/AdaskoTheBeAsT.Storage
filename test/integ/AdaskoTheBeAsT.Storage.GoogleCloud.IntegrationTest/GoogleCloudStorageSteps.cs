using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Google.Cloud.Storage.V1;
using Reqnroll;
using Testcontainers.FakeGcsServer;
using Xunit;

namespace AdaskoTheBeAsT.Storage.GoogleCloud.IntegrationTest;

[Binding]
public sealed class GoogleCloudStorageSteps : IAsyncDisposable
{
    private FakeGcsServerContainer? _container;
    private StorageClient? _gcsClient;
    private GoogleCloudStorage? _store;
    private StorageWriteReceipt? _lastReceipt;

    [Given("a running FakeGcsServer bucket store")]
    public async Task GivenARunningFakeGcsServerBucketStoreAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        _store?.Dispose();
        _gcsClient?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        _container = new FakeGcsServerBuilder("fsouza/fake-gcs-server:1.54.0").Build();
        await _container.StartAsync(ct);

        var endpoint = _container.GetConnectionString().TrimEnd('/');
        var baseUri = endpoint.EndsWith("/storage/v1", StringComparison.OrdinalIgnoreCase)
            ? endpoint + "/"
            : endpoint + "/storage/v1/";

        _gcsClient = await new StorageClientBuilder
        {
            BaseUri = baseUri,
            UnauthenticatedAccess = true,
        }.BuildAsync(ct);

        var bucket = $"storage-{Guid.NewGuid():N}";
        await _gcsClient.CreateBucketAsync("test-project", bucket, cancellationToken: ct);
        _store = new GoogleCloudStorage("gcs-emulator", bucket, _gcsClient);
    }

    [When("I upload GCS object {string} with content {string}")]
    public async Task WhenIUploadGcsObjectWithContentAsync(
        string key,
        string content)
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = Encoding.UTF8.GetBytes(content);
        await using var stream = new MemoryStream(bytes);
        _lastReceipt = await _store!.WriteAsync(new StorageWriteRequest(key, "text/plain", bytes.Length), stream, ct);
    }

    [Then("downloading GCS object {string} bytes {long} to {long} should return {string}")]
    public async Task ThenDownloadingGcsObjectBytesShouldReturnAsync(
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

    [Then("tagging GCS object {string} with {string} = {string} should persist")]
    public async Task ThenTaggingGcsObjectShouldPersistAsync(
        string key,
        string tagKey,
        string tagValue)
    {
        var ct = TestContext.Current.CancellationToken;
        await _store!.SetTagsAsync(
            key,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [tagKey] = tagValue,
            },
            _lastReceipt?.Version,
            ct);
        var tags = await _store.GetTagsAsync(key, ct);
        tags[tagKey].Should().Be(tagValue);
    }

    [Then("copying GCS object {string} to {string} should succeed")]
    public async Task ThenCopyingGcsObjectShouldSucceedAsync(
        string sourceKey,
        string destKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var copy = await _store!.CopyAsync(sourceKey, destKey, overwrite: false, _lastReceipt?.Version, ct);
        copy.Id.Should().Be(destKey);
    }

    [Then("deleting GCS object {string} should remove it")]
    public async Task ThenDeletingGcsObjectShouldRemoveItAsync(string key)
    {
        var ct = TestContext.Current.CancellationToken;
        await _store!.DeleteAsync(_lastReceipt ?? new StorageWriteReceipt(key), ct);
        var act = () => _store.GetMetadataAsync(key, ct);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    public async ValueTask DisposeAsync()
    {
        _store?.Dispose();
        _gcsClient?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

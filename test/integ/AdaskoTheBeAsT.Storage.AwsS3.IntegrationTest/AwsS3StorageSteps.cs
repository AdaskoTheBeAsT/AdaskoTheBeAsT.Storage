using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Amazon.Runtime;
using Amazon.S3;
using AwesomeAssertions;
using Reqnroll;
using Testcontainers.Minio;
using Xunit;

namespace AdaskoTheBeAsT.Storage.AwsS3.IntegrationTest;

[Binding]
public sealed class AwsS3StorageSteps : IAsyncDisposable
{
    private MinioContainer? _container;
    private AmazonS3Client? _s3Client;
    private AwsS3Storage? _store;
    private StorageWriteReceipt? _lastReceipt;

    [Given("a running MinIO S3 bucket store")]
    public async Task GivenARunningMinioS3BucketStoreAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        _store?.Dispose();
        _s3Client?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        _container = new MinioBuilder("cgr.dev/chainguard/minio:latest").Build();
        await _container.StartAsync(ct);

        _s3Client = new AmazonS3Client(
            new BasicAWSCredentials(_container.GetAccessKey(), _container.GetSecretKey()),
            new AmazonS3Config
            {
                ServiceURL = _container.GetConnectionString(),
                AuthenticationRegion = "us-east-1",
                ForcePathStyle = true,
            });
        var bucket = $"storage-{Guid.NewGuid():N}";
        await _s3Client.PutBucketAsync(bucket, ct);
        _store = new AwsS3Storage("minio", bucket, _s3Client, useObjectVersioning: false);
    }

    [When("I upload S3 object {string} with content {string}")]
    public async Task WhenIUploadS3ObjectWithContentAsync(
        string key,
        string content)
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = Encoding.UTF8.GetBytes(content);
        await using var stream = new MemoryStream(bytes);
        _lastReceipt = await _store!.WriteAsync(new StorageWriteRequest(key, "text/plain", bytes.Length), stream, ct);
    }

    [Then("downloading S3 object {string} bytes {long} to {long} should return {string}")]
    public async Task ThenDownloadingS3ObjectBytesShouldReturnAsync(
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

    [Then("tagging S3 object {string} with {string} = {string} should persist")]
    public async Task ThenTaggingS3ObjectShouldPersistAsync(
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
            cancellationToken: ct);
        var tags = await _store.GetTagsAsync(key, ct);
        tags[tagKey].Should().Be(tagValue);
    }

    [Then("copying S3 object {string} to {string} should succeed")]
    public async Task ThenCopyingS3ObjectShouldSucceedAsync(
        string sourceKey,
        string destKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var copy = await _store!.CopyAsync(sourceKey, destKey, overwrite: false, cancellationToken: ct);
        copy.Id.Should().Be(destKey);
    }

    [Then("generating an S3 presigned upload URL for {string} should return a PUT URI")]
    public async Task ThenGeneratingS3PresignedUrlShouldReturnPutUriAsync(string key)
    {
        var ct = TestContext.Current.CancellationToken;
        var target = await _store!.CreatePresignedUploadAsync(
            new PresignedUploadRequest(key, TimeSpan.FromMinutes(5), "text/plain"),
            ct);
        target.HttpMethod.Should().Be("PUT");
        target.UploadUri.Should().NotBeNull();
    }

    [Then("deleting S3 object {string} should remove it")]
    public async Task ThenDeletingS3ObjectShouldRemoveItAsync(string key)
    {
        var ct = TestContext.Current.CancellationToken;
        await _store!.DeleteAsync(_lastReceipt ?? new StorageWriteReceipt(key), ct);
        var act = () => _store.GetMetadataAsync(key, ct);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    public async ValueTask DisposeAsync()
    {
        _store?.Dispose();
        _s3Client?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

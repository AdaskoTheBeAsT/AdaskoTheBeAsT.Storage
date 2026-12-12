using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Azure;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.Storage.AzureBlob.Test;

public sealed class AzureBlobStorageTests
{
    [Fact]
    public async Task WriteShouldApplyPrefixAndReturnVersionReceiptAsync()
    {
        var mockClient = new Mock<IBlobStorageClient>(MockBehavior.Strict);
        var info = BlobsModelFactory.BlobContentInfo(
            new ETag("\"0x8DC1\""),
            DateTimeOffset.UtcNow,
            contentHash: null,
            versionId: "2026-01-01T00:00:00.0000000Z",
            encryptionKeySha256: null,
            encryptionScope: null,
            blobSequenceNumber: 0);

        mockClient
            .Setup(c => c.UploadAsync(
                "tenant/uploads/file.txt",
                It.IsAny<Stream>(),
                5,
                "text/plain",
                overwrite: false,
                4 * 1024 * 1024,
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<IProgress<long>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(info);

        var store = new AzureBlobStorage("az", mockClient.Object, prefix: "tenant");
        store.ProviderName.Should().Be(nameof(AzureBlob));

        await using var src = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var receipt = await store.WriteAsync(
            new StorageWriteRequest("uploads/file.txt", "text/plain", 5),
            src,
            TestContext.Current.CancellationToken);

        receipt.Id.Should().Be("uploads/file.txt");
        receipt.Version.Should().Be("2026-01-01T00:00:00.0000000Z");
        mockClient.VerifyAll();
    }

    [Fact]
    public async Task WriteShouldTranslatePreconditionFailedToAlreadyExistsWhenOverwriteFalseAsync()
    {
        var mockClient = new Mock<IBlobStorageClient>(MockBehavior.Strict);
        mockClient
            .Setup(c => c.UploadAsync(
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<long>(),
                It.IsAny<string>(),
                overwrite: false,
                It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<IProgress<long>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(412, "ConditionNotMet", "ConditionNotMet", innerException: null));

        var store = new AzureBlobStorage("az", mockClient.Object);
        var act = async () =>
        {
            await using var src = new MemoryStream(Encoding.UTF8.GetBytes("abc"));
            await store.WriteAsync(
                new StorageWriteRequest("dup.txt", "text/plain", 3, Overwrite: false),
                src,
                TestContext.Current.CancellationToken);
        };
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);
    }

    [Fact]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership transfers to StorageReadResult which is awaited/disposed.")]
    public async Task OpenReadShouldStreamRangeAndParseContentRangeAsync()
    {
        var mockClient = new Mock<IBlobStorageClient>(MockBehavior.Strict);
        var payload = Encoding.UTF8.GetBytes("world");
        var details = BlobsModelFactory.BlobDownloadDetails(
            blobType: BlobType.Block,
            contentLength: payload.Length,
            contentType: "text/plain",
            lastModified: DateTimeOffset.UtcNow,
            metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["k"] = "v",
            },
            contentRange: "bytes 6-10/11",
            versionId: "v1",
            eTag: new ETag("\"0x1\""));

#pragma warning disable IDISP001, IDISP004
        var streamingResult = BlobsModelFactory.BlobDownloadStreamingResult(new MemoryStream(payload), details);
#pragma warning restore IDISP001, IDISP004

        mockClient
            .Setup(c => c.OpenDownloadAsync(
                "doc.txt",
                new HttpRange(6, 5),
                new ETag("\"0x1\""),
                versionId: null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(streamingResult);

        var store = new AzureBlobStorage("az", mockClient.Object);
        await using var result = await store.OpenReadAsync(
            new StorageReadRequest("doc.txt", new StorageByteRange(6, 10), "\"0x1\""),
            TestContext.Current.CancellationToken);

        result.IsPartial.Should().BeTrue();
        result.ContentRange.Should().Be(new StorageContentRange(6, 10, 11));
        result.Version.Should().Be("v1");
        using var reader = new StreamReader(result.Content, Encoding.UTF8);
        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("world");
    }

    [Fact]
    public async Task TagsCopyDeleteAndPresignedUploadShouldDelegateToClientAsync()
    {
        var mockClient = new Mock<IBlobStorageClient>(MockBehavior.Strict);
        var props = BlobsModelFactory.BlobProperties(
            lastModified: DateTimeOffset.UtcNow,
            contentLength: 10,
            contentType: "application/octet-stream",
            eTag: new ETag("\"0x2\""),
            versionId: "v2");

        mockClient
            .Setup(c => c.SetTagsAsync(
                "item.bin",
                It.Is<IDictionary<string, string>>(d => d["scan"] == "clean"),
                "v1",
                ifMatch: null,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockClient
            .Setup(c => c.GetTagsAsync("item.bin", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["scan"] = "clean",
                });
        mockClient
            .Setup(c => c.CopyAsync(
                "item.bin",
                "copy.bin",
                overwrite: false,
                "v1",
                sourceIfMatch: null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(props);
        mockClient
            .Setup(c => c.DeleteIfExistsAsync("item.bin", ifMatch: null, "v1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(value: true);
        mockClient
            .Setup(c => c.CreatePresignedUploadUri("upload.bin", It.IsAny<DateTimeOffset>(), "application/pdf"))
            .Returns(new Uri("https://example.blob.core.windows.net/c/upload.bin?sig=abc"));

        var store = new AzureBlobStorage("az", mockClient.Object);

        await store.SetTagsAsync(
            "item.bin",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["scan"] = "clean",
            },
            expectedVersion: "v1",
            TestContext.Current.CancellationToken);

        var tags = await store.GetTagsAsync("item.bin", TestContext.Current.CancellationToken);
        tags["scan"].Should().Be("clean");

        var copied = await store.CopyAsync(
            "item.bin",
            "copy.bin",
            overwrite: false,
            "v1",
            TestContext.Current.CancellationToken);
        copied.Id.Should().Be("copy.bin");
        copied.Version.Should().Be("v2");

        await store.DeleteAsync(new StorageWriteReceipt("item.bin", "v1"), TestContext.Current.CancellationToken);

        var presigned = await store.CreatePresignedUploadAsync(
            new PresignedUploadRequest("upload.bin", TimeSpan.FromMinutes(5), "application/pdf"),
            TestContext.Current.CancellationToken);
        presigned.HttpMethod.Should().Be("PUT");
        presigned.RequiredHeaders["x-ms-blob-type"].Should().Be("BlockBlob");
        presigned.RequiredHeaders["Content-Type"].Should().Be("application/pdf");

        mockClient.VerifyAll();
    }

    [Theory]
    [InlineData(404, StorageError.NotFound)]
    [InlineData(409, StorageError.AlreadyExists)]
    [InlineData(412, StorageError.PreconditionFailed)]
    [InlineData(416, StorageError.RangeNotSatisfiable)]
    [InlineData(403, StorageError.Unauthorized)]
    [InlineData(503, StorageError.Unavailable)]
    public async Task GetMetadataShouldTranslateHttpStatusCodesAsync(
        int status,
        StorageError expected)
    {
        var mockClient = new Mock<IBlobStorageClient>(MockBehavior.Strict);
        mockClient
            .Setup(c => c.GetPropertiesAsync("a.txt", versionId: null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(status, "err"));

        var store = new AzureBlobStorage("az", mockClient.Object);
        var act = () => store.GetMetadataAsync("a.txt", TestContext.Current.CancellationToken);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(expected);
    }

    [Fact]
    public void ServiceCollectionExtensionsShouldBindFromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Storage:Azure:BlobStores:0:StoreName"] = "az-main",
                    ["Storage:Azure:BlobStores:0:ConnectionString"] = "UseDevelopmentStorage=true",
                    ["Storage:Azure:BlobStores:0:ContainerName"] = "uploads",
                })
            .Build();

        var services = new ServiceCollection();
        services.AddStorageAzureBlob(config);
        using var provider = services.BuildServiceProvider();

        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        resolver.ResolveRead("az-main").ProviderName.Should().Be(nameof(AzureBlob));
        resolver.TryResolveCapability<IPresignedUploadStorage>("az-main").Should().NotBeNull();
    }
}

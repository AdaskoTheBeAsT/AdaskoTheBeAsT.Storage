using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Google;
using Google.Cloud.Storage.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using GcsObject = Google.Apis.Storage.v1.Data.Object;

namespace AdaskoTheBeAsT.Storage.GoogleCloud.Test;

public sealed class GoogleCloudStorageTests
{
    [Fact]
    public async Task WriteShouldUseIfGenerationMatchZeroWhenOverwriteFalseAsync()
    {
        var mockClient = new Mock<IGcsStorageClient>(MockBehavior.Strict);
        mockClient
            .Setup(c => c.UploadObjectAsync(
                "my-bucket",
                "pref/doc.txt",
                "text/plain",
                It.IsAny<Stream>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.Is<UploadObjectOptions>(o => o.IfGenerationMatch == 0),
                It.IsAny<IProgress<long>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GcsObject
                {
                    Generation = 42,
                });

        using var store = new GoogleCloudStorage("gcs", "my-bucket", mockClient.Object, prefix: "pref");
        store.ProviderName.Should().Be(nameof(GoogleCloud));

        await using var src = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var receipt = await store.WriteAsync(
            new StorageWriteRequest("doc.txt", "text/plain", 5, Overwrite: false),
            src,
            TestContext.Current.CancellationToken);

        receipt.Id.Should().Be("doc.txt");
        receipt.Version.Should().Be("42");
        mockClient.VerifyAll();
    }

    [Fact]
    public async Task OpenReadShouldStreamViaPipeWithRangeAndGenerationPinningAsync()
    {
        var mockClient = new Mock<IGcsStorageClient>(MockBehavior.Strict);
        mockClient
            .Setup(c => c.GetObjectAsync(
                "my-bucket",
                "doc.txt",
                It.Is<GetObjectOptions>(o => o.IfGenerationMatch == 99),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GcsObject
                {
                    Size = 11,
                    Generation = 99,
                    ContentType = "text/plain",
                });
        mockClient
            .Setup(c => c.DownloadObjectAsync(
                "my-bucket",
                "doc.txt",
                It.IsAny<Stream>(),
                It.Is<DownloadObjectOptions>(o => o.IfGenerationMatch == 99 && o.Range != null),
                It.IsAny<CancellationToken>()))
            .Callback((
                string _,
                string _,
                Stream dest,
                DownloadObjectOptions? _,
                CancellationToken _) =>
            {
                var bytes = Encoding.UTF8.GetBytes("world");
                dest.Write(bytes, 0, bytes.Length);
            })
            .Returns(Task.CompletedTask);

        using var store = new GoogleCloudStorage("gcs", "my-bucket", mockClient.Object);
        await using var result = await store.OpenReadAsync(
            new StorageReadRequest("doc.txt", new StorageByteRange(6, 10), "99"),
            TestContext.Current.CancellationToken);

        result.IsPartial.Should().BeTrue();
        result.ContentRange.Should().Be(new StorageContentRange(6, 10, 11));
        result.Version.Should().Be("99");
        using var reader = new StreamReader(result.Content, Encoding.UTF8);
        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("world");
    }

    [Fact]
    public async Task TagsCopyAndDeleteShouldDelegateToClientAsync()
    {
        var mockClient = new Mock<IGcsStorageClient>(MockBehavior.Strict);
        mockClient
            .Setup(c => c.PatchObjectAsync(
                It.Is<GcsObject>(o => o.Bucket == "b" && o.Name == "a.txt" && o.Metadata["verdict"] == "clean"),
                It.Is<PatchObjectOptions>(o => o.IfGenerationMatch == 10),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GcsObject
                {
                    Generation = 10,
                });
        mockClient
            .Setup(c => c.GetObjectAsync("b", "a.txt", options: null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GcsObject
                {
                    Generation = 10,
                    Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["verdict"] = "clean",
                    },
                });
        mockClient
            .Setup(c => c.CopyObjectAsync(
                "b",
                "a.txt",
                "b",
                "c.txt",
                It.Is<CopyObjectOptions>(o => o.IfGenerationMatch == 0 && o.IfSourceGenerationMatch == 10),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GcsObject
                {
                    Generation = 11,
                });
        mockClient
            .Setup(c => c.DeleteObjectAsync(
                "b",
                "a.txt",
                It.Is<DeleteObjectOptions>(o => o.IfGenerationMatch == 10),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        using var store = new GoogleCloudStorage("gcs", "b", mockClient.Object);

        await store.SetTagsAsync(
            "a.txt",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["verdict"] = "clean",
            },
            expectedVersion: "10",
            TestContext.Current.CancellationToken);
        var tags = await store.GetTagsAsync("a.txt", TestContext.Current.CancellationToken);
        tags["verdict"].Should().Be("clean");

        var copied = await store.CopyAsync(
            "a.txt",
            "c.txt",
            overwrite: false,
            "10",
            TestContext.Current.CancellationToken);
        copied.Id.Should().Be("c.txt");
        copied.Version.Should().Be("11");

        await store.DeleteAsync(new StorageWriteReceipt("a.txt", "10"), TestContext.Current.CancellationToken);
        mockClient.VerifyAll();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, StorageError.NotFound)]
    [InlineData(HttpStatusCode.PreconditionFailed, StorageError.PreconditionFailed)]
    [InlineData(HttpStatusCode.Forbidden, StorageError.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable, StorageError.Unavailable)]
    public async Task GetMetadataShouldTranslateGoogleApiExceptionsAsync(
        HttpStatusCode status,
        StorageError expected)
    {
        var mockClient = new Mock<IGcsStorageClient>(MockBehavior.Strict);
        mockClient
            .Setup(c => c.GetObjectAsync("b", "x.txt", options: null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(
                new GoogleApiException("gcs", "err")
                {
                    HttpStatusCode = status,
                });

        var act = async () =>
        {
            using var store = new GoogleCloudStorage("gcs", "b", mockClient.Object);
            await store.GetMetadataAsync("x.txt", TestContext.Current.CancellationToken);
        };
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(expected);
    }

    [Fact]
    public void ServiceCollectionExtensionsShouldBindFromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Storage:GoogleCloud:GcsStores:0:StoreName"] = "gcs-main",
                    ["Storage:GoogleCloud:GcsStores:0:BucketName"] = "test-bucket",
                    ["Storage:GoogleCloud:GcsStores:0:EndpointUri"] = "http://localhost:4443/storage/v1/",
                    ["Storage:GoogleCloud:GcsStores:0:UseUnauthenticatedAccess"] = "true",
                })
            .Build();

        var services = new ServiceCollection();
        services.AddStorageGoogleCloud(config);
        using var provider = services.BuildServiceProvider();

        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        resolver.ResolveRead("gcs-main").ProviderName.Should().Be(nameof(GoogleCloud));
        resolver.TryResolveCapability<IObjectTagStorage>("gcs-main").Should().NotBeNull();
    }
}

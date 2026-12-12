using System;
using System.IO;
using System.Net;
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

public sealed class GoogleCloudEdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IfMatchParsingErrorTranslationAndDiExtensionsWorkAsync()
    {
        var mockClient = new Mock<IGcsStorageClient>(MockBehavior.Strict);
        mockClient
            .Setup(c => c.GetObjectAsync(
                "bkt",
                "a.txt",
                It.Is<GetObjectOptions?>(o => o == null || o.IfGenerationMatch == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GcsObject
                {
                    Size = 2,
                    Generation = 10,
                    ContentType = "text/plain",
                });
        mockClient
            .Setup(c => c.DownloadObjectAsync(
                "bkt",
                "a.txt",
                It.IsAny<Stream>(),
                It.IsAny<DownloadObjectOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback((
                string _,
                string _,
                Stream dest,
                DownloadObjectOptions? _,
                CancellationToken _) => dest.Write("hi"u8))
            .Returns(Task.CompletedTask);

        using (var store = new GoogleCloudStorage("gcs", "bkt", mockClient.Object))
        {
            // Wildcard IfMatch -> null generation precondition
            await using (var r1 = await store.OpenReadAsync(new StorageReadRequest("a.txt", IfMatch: "*"), Token))
            {
                r1.Length.Should().Be(2);
            }

            // Null IfMatch
            await using (var r2 = await store.OpenReadAsync(new StorageReadRequest("a.txt"), Token))
            {
                r2.Version.Should().Be("10");
            }

            // Non-numeric / non-positive IfMatch -> PreconditionFailed
            var badGen = async () => await store.OpenReadAsync(
                new StorageReadRequest("a.txt", IfMatch: "not-a-gen"),
                Token);
            (await badGen.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.PreconditionFailed);

            var zeroGen = async () => await store.OpenReadAsync(new StorageReadRequest("a.txt", IfMatch: "0"), Token);
            (await zeroGen.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.PreconditionFailed);
        }

        // Error translation cases
        var statusCases = new (HttpStatusCode Code, StorageError Expected)[]
        {
            (HttpStatusCode.Conflict, StorageError.AlreadyExists),
            (HttpStatusCode.PreconditionFailed, StorageError.PreconditionFailed),
            (HttpStatusCode.RequestedRangeNotSatisfiable, StorageError.RangeNotSatisfiable),
            (HttpStatusCode.Forbidden, StorageError.Unauthorized),
            (HttpStatusCode.TooManyRequests, StorageError.Unavailable),
            (HttpStatusCode.BadRequest, StorageError.IoFailure),
        };
        foreach (var (code, expected) in statusCases)
        {
            var errMock = new Mock<IGcsStorageClient>(MockBehavior.Strict);
            errMock
                .Setup(c => c.GetObjectAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<GetObjectOptions?>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(
                    new GoogleApiException("gcs", "err")
                    {
                        HttpStatusCode = code,
                    });
            using var errStore = new GoogleCloudStorage("gcs", "bkt", errMock.Object);
            var act = async () => await errStore.GetMetadataAsync("a.txt", Token);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(expected);
        }

        // Options validation & DI extensions (Action + empty config)
        Action badStore = () =>
        {
            using var _ = new GoogleCloudStorage(
                new GoogleCloudStorageOptions
                {
                    StoreName = string.Empty,
                    BucketName = "b",
                });
        };
        badStore.Should().Throw<ArgumentException>();
        Action badBucket = () =>
        {
            using var _ = new GoogleCloudStorage(
                new GoogleCloudStorageOptions
                {
                    StoreName = "s",
                    BucketName = string.Empty,
                });
        };
        badBucket.Should().Throw<ArgumentException>();

        var services = new ServiceCollection();
        services.AddStorageGoogleCloud(o =>
        {
            o.StoreName = "gcs-act";
            o.BucketName = "bkt";
            o.UseUnauthenticatedAccess = true;
            o.EndpointUri = "http://localhost:4443";
        });
        services.AddStorageGoogleCloud(new ConfigurationBuilder().Build());
        await using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IStorageStoreResolver>().Resolve("gcs-act").Should().BeOfType<GoogleCloudStorage>();
    }
}

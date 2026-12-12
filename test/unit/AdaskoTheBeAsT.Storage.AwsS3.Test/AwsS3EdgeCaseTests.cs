using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Amazon.S3;
using Amazon.S3.Model;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.Storage.AwsS3.Test;

public sealed class AwsS3EdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReadMetadataRangeIfMatchCustomMetadataAndUnsupportedRangeWorkAsync()
    {
        var mockS3 = new Mock<IAmazonS3>(MockBehavior.Strict);

        // Write with custom metadata
        mockS3
            .Setup(c => c.PutObjectAsync(
                It.Is<PutObjectRequest>(r =>
                    r.Metadata["x-amz-meta-author"] == "adam" || r.Metadata["author"] == "adam"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new PutObjectResponse
                {
                    ETag = "\"et1\"",
                });

        // OpenRead with VersionId + open-ended Range + custom metadata
        mockS3
            .Setup(c => c.GetObjectAsync(
                It.Is<GetObjectRequest>(r =>
                    r.VersionId == "ver42"
                    && r.ByteRange != null
                    && r.ByteRange.FormattedByteRange == "bytes=2-"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
#pragma warning disable IDISP001, IDISP004
                var resp = new GetObjectResponse
                {
                    HttpStatusCode = HttpStatusCode.PartialContent,
                    ContentRange = "bytes 2-4/5",
                    ContentLength = 3,
                    ETag = "\"et1\"",
                    VersionId = "ver42",
                    LastModified = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
                    ResponseStream = new MemoryStream("llo"u8.ToArray()),
                };
#pragma warning restore IDISP001, IDISP004
                resp.Metadata["x-amz-meta-author"] = "adam";
                resp.Metadata["plain"] = "val";
                return resp;
            });

        // OpenRead with ETag IfMatch + "*" IfMatch
        mockS3
            .Setup(c => c.GetObjectAsync(
                It.Is<GetObjectRequest>(r => r.EtagToMatch == "\"et1\"" && r.ByteRange == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
#pragma warning disable IDISP001, IDISP004
                new GetObjectResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    ContentLength = 5,
                    ETag = "\"et1\"",
                    ResponseStream = new MemoryStream("hello"u8.ToArray()),
                });
#pragma warning restore IDISP001, IDISP004

        mockS3
            .Setup(c => c.GetObjectAsync(
                It.Is<GetObjectRequest>(r =>
                    r.EtagToMatch == null
                    && r.VersionId == null
                    && r.ByteRange != null
                    && r.ByteRange.Start == 0
                    && r.ByteRange.End == 2),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
#pragma warning disable IDISP001, IDISP004
                new GetObjectResponse
                {
                    HttpStatusCode = HttpStatusCode.OK, // Non-206 for ranged request -> UnsupportedRange
                    ContentLength = 5,
                    ResponseStream = new MemoryStream("hello"u8.ToArray()),
                });
#pragma warning restore IDISP001, IDISP004

        using var store = new AwsS3Storage("s3", "bucket", mockS3.Object, useObjectVersioning: true);

        await using (var src = new MemoryStream("hello"u8.ToArray()))
        {
            var metaDict = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["author"] = "adam",
            };
            var receipt = await store.WriteAsync(
                new StorageWriteRequest("a.txt", "text/plain", 5, Overwrite: true, Metadata: metaDict),
                src,
                Token);
            receipt.Version.Should().Be("\"et1\"");
        }

        await using (var r1 = await store.OpenReadAsync(
                         new StorageReadRequest("a.txt", new StorageByteRange(2, To: null), IfMatch: "ver42"),
                         Token))
        {
            r1.Metadata!.CustomMetadata.Should().ContainKey("author");
            r1.Metadata.CustomMetadata.Should().ContainKey("plain");
            r1.Version.Should().Be("ver42");
        }

        await using (var r2 = await store.OpenReadAsync(
                         new StorageReadRequest("a.txt", IfMatch: "\"et1\""),
                         Token))
        {
            r2.Length.Should().Be(5);
        }

        var unsupAct = async () => await store.OpenReadAsync(
            new StorageReadRequest("a.txt", new StorageByteRange(0, 2), IfMatch: "*"),
            Token);
        (await unsupAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.UnsupportedRange);
    }

    [Fact]
    public async Task DeleteCopyErrorMappingAndDisposedGuardWorkAsync()
    {
        var mockS3 = new Mock<IAmazonS3>(MockBehavior.Strict);

        mockS3
            .Setup(c => c.DeleteObjectAsync(
                It.Is<DeleteObjectRequest>(r => r.VersionId == null && r.IfMatch == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        mockS3
            .Setup(c => c.DeleteObjectAsync(
                It.Is<DeleteObjectRequest>(r => r.IfMatch == "\"et1\""),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        mockS3
            .Setup(c => c.CopyObjectAsync(
                It.Is<CopyObjectRequest>(r => r.ETagToMatch == "\"et1\""),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new CopyObjectResponse
                {
                    ETag = "\"et2\"",
                });

        using (var store = new AwsS3Storage("s3", "bucket", mockS3.Object, useObjectVersioning: true))
        {
            await store.DeleteAsync(new StorageWriteReceipt("k.txt"), Token);
            await store.DeleteAsync(new StorageWriteReceipt("k.txt", "\"et1\""), Token);

            var copy = await store.CopyAsync(
                "src.txt",
                "dst.txt",
                overwrite: true,
                expectedSourceVersion: "\"et1\"",
                Token);
            copy.Version.Should().Be("\"et2\"");
        }

        // Error mapping cases
        var statusCases = new (HttpStatusCode Code, string? ErrCode, StorageError Expected)[]
        {
            (HttpStatusCode.Conflict, null, StorageError.AlreadyExists),
            (HttpStatusCode.PreconditionFailed, "PreconditionFailed", StorageError.PreconditionFailed),
            (HttpStatusCode.RequestedRangeNotSatisfiable, "InvalidRange", StorageError.RangeNotSatisfiable),
            (HttpStatusCode.Forbidden, null, StorageError.Unauthorized),
            (HttpStatusCode.TooManyRequests, null, StorageError.Unavailable),
            (HttpStatusCode.BadRequest, null, StorageError.IoFailure),
        };

        foreach (var (code, errCode, expected) in statusCases)
        {
            var errMock = new Mock<IAmazonS3>(MockBehavior.Strict);
            errMock
                .Setup(c => c.GetObjectMetadataAsync(
                    It.IsAny<GetObjectMetadataRequest>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(
                    new AmazonS3Exception("err")
                    {
                        StatusCode = code,
                        ErrorCode = errCode,
                    });
            using var errStore = new AwsS3Storage("s3", "bucket", errMock.Object);
            var act = async () => await errStore.GetMetadataAsync("k.txt", Token);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(expected);
        }

        // Action overload and empty config DI registration
        var services = new ServiceCollection();
        services.AddStorageAwsS3(o =>
        {
            o.StoreName = "s3-act";
            o.BucketName = "bkt";
            o.Region = "us-east-1";
            o.AccessKeyId = "ak";
            o.SecretAccessKey = "sk";
        });
        services.AddStorageAwsS3(new ConfigurationBuilder().Build());
        await using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IStorageStoreResolver>().Resolve("s3-act").Should().BeOfType<AwsS3Storage>();
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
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

public sealed class AwsS3StorageTests
{
    [Fact]
    public async Task WriteSinglePartShouldSetIfNoneMatchAndReturnVersionAsync()
    {
        var mockS3 = new Mock<IAmazonS3>(MockBehavior.Strict);
        mockS3
            .Setup(c => c.PutObjectAsync(
                It.Is<PutObjectRequest>(r =>
                    r.BucketName == "my-bucket"
                    && r.Key == "p/doc.txt"
                    && r.IfNoneMatch == "*"
                    && r.ContentType == "text/plain"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new PutObjectResponse
                {
                    ETag = "\"etag1\"",
                    VersionId = "ver1",
                });

        using var store = new AwsS3Storage("s3", "my-bucket", mockS3.Object, prefix: "p");
        store.ProviderName.Should().Be(nameof(AwsS3));

        await using var src = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var receipt = await store.WriteAsync(
            new StorageWriteRequest("doc.txt", "text/plain", 5, Overwrite: false),
            src,
            TestContext.Current.CancellationToken);

        receipt.Id.Should().Be("doc.txt");
        receipt.Version.Should().Be("ver1");
        mockS3.VerifyAll();
    }

    [Fact]
    public async Task WriteMultipartShouldSplitPartsAndCompleteAsync()
    {
        var mockS3 = new Mock<IAmazonS3>(MockBehavior.Strict);
        mockS3
            .Setup(c => c.InitiateMultipartUploadAsync(
                It.IsAny<InitiateMultipartUploadRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new InitiateMultipartUploadResponse
                {
                    UploadId = "up-1",
                });
        mockS3
            .Setup(c => c.UploadPartAsync(
                It.Is<UploadPartRequest>(r => r.UploadId == "up-1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                    UploadPartRequest r,
                    CancellationToken _) =>
                new UploadPartResponse
                {
                    ETag = string.Create(CultureInfo.InvariantCulture, $"\"p{r.PartNumber}\""),
                });
        mockS3
            .Setup(c => c.CompleteMultipartUploadAsync(
                It.Is<CompleteMultipartUploadRequest>(r =>
                    r.UploadId == "up-1" && r.PartETags.Count == 2 && r.IfNoneMatch == "*"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new CompleteMultipartUploadResponse
                {
                    ETag = "\"final\"",
                    VersionId = "v-multi",
                });

        using var store = new AwsS3Storage("s3", "my-bucket", mockS3.Object, partSizeBytes: 4);
        await using var src = new MemoryStream(Encoding.UTF8.GetBytes("12345678"));
        var receipt = await store.WriteAsync(
            new StorageWriteRequest("big.bin", "application/octet-stream", 8),
            src,
            TestContext.Current.CancellationToken);

        receipt.Version.Should().Be("v-multi");
        mockS3.VerifyAll();
    }

    [Fact]
    public async Task WriteMultipartShouldAbortUploadOnPartFailureAsync()
    {
        var mockS3 = new Mock<IAmazonS3>(MockBehavior.Strict);
        mockS3
            .Setup(c => c.InitiateMultipartUploadAsync(
                It.IsAny<InitiateMultipartUploadRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new InitiateMultipartUploadResponse
                {
                    UploadId = "up-fail",
                });
        mockS3
            .Setup(c => c.UploadPartAsync(It.IsAny<UploadPartRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(
                new AmazonS3Exception("boom")
                {
                    StatusCode = HttpStatusCode.ServiceUnavailable,
                });
        mockS3
            .Setup(c => c.AbortMultipartUploadAsync(
                It.Is<AbortMultipartUploadRequest>(r => r.UploadId == "up-fail"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AbortMultipartUploadResponse());

        var act = async () =>
        {
            using var store = new AwsS3Storage("s3", "my-bucket", mockS3.Object, partSizeBytes: 4);
            await using var src = new MemoryStream(Encoding.UTF8.GetBytes("12345678"));
            await store.WriteAsync(
                new StorageWriteRequest("big.bin", "application/octet-stream", 8),
                src,
                TestContext.Current.CancellationToken);
        };
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);
        mockS3.VerifyAll();
    }

    [Fact]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership transfers to StorageReadResult which is awaited/disposed.")]
    public async Task OpenReadShouldSupportByteRangeAndRejectNonPartialResponseAsync()
    {
        var mockS3 = new Mock<IAmazonS3>(MockBehavior.Strict);
#pragma warning disable IDISP004
        mockS3
            .Setup(c => c.GetObjectAsync(
                It.Is<GetObjectRequest>(r => r.BucketName == "b" && r.Key == "f.txt" && r.ByteRange != null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GetObjectResponse
                {
                    HttpStatusCode = HttpStatusCode.PartialContent,
                    ContentRange = "bytes 0-3/10",
                    ETag = "\"e1\"",
                    ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes("abcd")),
                });
#pragma warning restore IDISP004

        using var store = new AwsS3Storage("s3", "b", mockS3.Object);
        await using var result = await store.OpenReadAsync(
            new StorageReadRequest("f.txt", new StorageByteRange(0, 3)),
            TestContext.Current.CancellationToken);

        result.IsPartial.Should().BeTrue();
        result.ContentRange.Should().Be(new StorageContentRange(0, 3, 10));
        using var reader = new StreamReader(result.Content, Encoding.UTF8);
        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("abcd");
    }

    [Fact]
    public async Task TagsCopyDeleteAndPresignedUploadShouldDelegateToClientAsync()
    {
        var mockS3 = new Mock<IAmazonS3>(MockBehavior.Strict);
        mockS3
            .Setup(c => c.PutObjectTaggingAsync(It.IsAny<PutObjectTaggingRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PutObjectTaggingResponse());
        mockS3
            .Setup(c => c.GetObjectTaggingAsync(It.IsAny<GetObjectTaggingRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GetObjectTaggingResponse
                {
                    Tagging =
                    [
                        new Tag
                        {
                            Key = "env",
                            Value = "prod",
                        },
                    ],
                });
        mockS3
            .Setup(c => c.GetObjectMetadataAsync(
                It.Is<GetObjectMetadataRequest>(r => r.Key == "dst.bin"),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(
                new AmazonS3Exception("not found")
                {
                    StatusCode = HttpStatusCode.NotFound,
                    ErrorCode = "NoSuchKey",
                });
        mockS3
            .Setup(c => c.CopyObjectAsync(It.IsAny<CopyObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new CopyObjectResponse
                {
                    ETag = "\"copy-etag\"",
                    VersionId = "v2",
                });
        mockS3
            .Setup(c => c.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());
        mockS3
            .Setup(c => c.GetPreSignedURLAsync(It.IsAny<GetPreSignedUrlRequest>()))
            .ReturnsAsync("https://my-bucket.s3.amazonaws.com/up.bin?X-Amz-Signature=123");

        using var store = new AwsS3Storage("s3", "my-bucket", mockS3.Object);

        await store.SetTagsAsync(
            "src.bin",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["env"] = "prod",
            },
            expectedVersion: "v1",
            TestContext.Current.CancellationToken);
        var tags = await store.GetTagsAsync("src.bin", TestContext.Current.CancellationToken);
        tags["env"].Should().Be("prod");

        var copied = await store.CopyAsync(
            "src.bin",
            "dst.bin",
            overwrite: false,
            "v1",
            TestContext.Current.CancellationToken);
        copied.Id.Should().Be("dst.bin");
        copied.Version.Should().Be("v2");

        await store.DeleteAsync(new StorageWriteReceipt("src.bin", "v1"), TestContext.Current.CancellationToken);

        var presigned = await store.CreatePresignedUploadAsync(
            new PresignedUploadRequest("up.bin", TimeSpan.FromMinutes(10), "application/octet-stream"),
            TestContext.Current.CancellationToken);
        presigned.HttpMethod.Should().Be("PUT");
        presigned.UploadUri.AbsoluteUri.Should().Contain("X-Amz-Signature=123");

        mockS3.VerifyAll();
    }

    [Fact]
    public void ServiceCollectionExtensionsShouldBindFromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Storage:Aws:S3Stores:0:StoreName"] = "s3-main",
                    ["Storage:Aws:S3Stores:0:BucketName"] = "test-bucket",
                    ["Storage:Aws:S3Stores:0:Region"] = "us-east-1",
                    ["Storage:Aws:S3Stores:0:ServiceUrl"] = "http://localhost:9000",
                    ["Storage:Aws:S3Stores:0:ForcePathStyle"] = "true",
                    ["Storage:Aws:S3Stores:0:AccessKeyId"] = "minioadmin",
                    ["Storage:Aws:S3Stores:0:SecretAccessKey"] = "minioadmin",
                })
            .Build();

        var services = new ServiceCollection();
        services.AddStorageAwsS3(config);
        using var provider = services.BuildServiceProvider();

        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        resolver.ResolveRead("s3-main").ProviderName.Should().Be(nameof(AwsS3));
        resolver.TryResolveCapability<IPresignedUploadStorage>("s3-main").Should().NotBeNull();
    }
}

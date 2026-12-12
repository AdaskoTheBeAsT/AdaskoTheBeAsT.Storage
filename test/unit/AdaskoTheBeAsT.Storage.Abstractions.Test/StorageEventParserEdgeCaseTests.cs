using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Abstractions.Test;

public sealed class StorageEventParserEdgeCaseTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{invalid json")]
    [InlineData("[]")]
    [InlineData("{\"Records\":[]}")]
    [InlineData(
        "{\"Records\":[{\"eventName\":\"ObjectRemoved:Delete\",\"s3\":{\"bucket\":{\"name\":\"b\"},\"object\":{\"key\":\"k\"}}}]}")]
    [InlineData("{\"Records\":[{\"eventName\":\"ObjectCreated:Put\"}]}")]
    [InlineData(
        "{\"Records\":[{\"eventName\":\"ObjectCreated:Put\",\"s3\":{\"bucket\":{},\"object\":{\"key\":\"k\"}}}]}")]
    [InlineData(
        "{\"detail-type\":\"Object Deleted\",\"detail\":{\"bucket\":{\"name\":\"b\"},\"object\":{\"key\":\"k\"}}}")]
    [InlineData("{\"detail-type\":\"Object Created\",\"detail\":{}}")]
    [InlineData("{\"detail-type\":\"Object Created\",\"detail\":{\"bucket\":{\"name\":\"b\"},\"object\":{}}}")]
    [InlineData("{\"other\":1}")]
    public void AwsS3ParserRejectsMalformedAndUnsupportedPayloads(string payload)
    {
        var ok = AwsS3StorageEventParser.TryParse(
            payload,
            defaultStoreName: "s3-store",
            bucketStoreMappings: null,
            out var evt,
            out var error);

        ok.Should().BeFalse();
        evt.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void AwsS3ParserHandlesUnmappedBucketEtagFallbackAndSnsEdgeCases()
    {
        const string recordJson = """
                                  {
                                    "Records": [
                                      {
                                        "eventName": "ObjectCreated:Put",
                                        "s3": {
                                          "bucket": { "name": "unmapped-bucket" },
                                          "object": { "key": "a+b.txt", "eTag": "etag-99" }
                                        }
                                      }
                                    ]
                                  }
                                  """;

        var okUnmapped = AwsS3StorageEventParser.TryParse(
            recordJson,
            defaultStoreName: null,
            bucketStoreMappings: null,
            out var evt1,
            out var err1);
        okUnmapped.Should().BeFalse();
        evt1.Should().BeNull();
        err1.Should().Contain("unmapped-bucket");

        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["unmapped-bucket"] = "mapped-s3",
        };
        var okMapped = AwsS3StorageEventParser.TryParse(
            recordJson,
            defaultStoreName: null,
            mappings,
            out var evt2,
            out _);
        okMapped.Should().BeTrue();
        evt2!.StoreName.Should().Be("mapped-s3");
        evt2.VersionId.Should().Be("etag-99");
        evt2.ObjectKey.Should().Be("a b.txt");

        AwsS3StorageEventParser.UnwrapSnsNotificationEnvelope(string.Empty).Should().BeEmpty();
        AwsS3StorageEventParser.UnwrapSnsNotificationEnvelope("{bad").Should().Be("{bad");
        AwsS3StorageEventParser.UnwrapSnsNotificationEnvelope("{\"Type\":\"SubscriptionConfirmation\"}")
            .Should()
            .Be("{\"Type\":\"SubscriptionConfirmation\"}");
        AwsS3StorageEventParser.UnwrapSnsNotificationEnvelope("{\"Type\":\"Notification\"}")
            .Should()
            .Be("{\"Type\":\"Notification\"}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("{bad")]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData(
        "{\"eventType\":\"Microsoft.Storage.BlobDeleted\",\"data\":{\"url\":\"https://acct.blob.core.windows.net/c/k\"}}")]
    [InlineData("{\"eventType\":\"Microsoft.Storage.BlobCreated\"}")]
    [InlineData("{\"eventType\":\"Microsoft.Storage.BlobCreated\",\"data\":{\"url\":\"not-a-uri\"}}")]
    [InlineData(
        "{\"eventType\":\"Microsoft.Storage.BlobCreated\",\"data\":{\"url\":\"https://acct.blob.core.windows.net/onlycontainer\"}}")]
    [InlineData(
        "{\"eventType\":\"Microsoft.Storage.BlobCreated\",\"data\":{\"url\":\"https://acct.blob.core.windows.net/c/\"}}")]
    public void AzureBlobParserRejectsMalformedAndUnsupportedPayloads(string payload)
    {
        var ok = AzureBlobCreatedStorageEventParser.TryParse(
            payload,
            defaultStoreName: "az-store",
            containerStoreMappings: null,
            out var evt,
            out var error);

        ok.Should().BeFalse();
        evt.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void AzureBlobParserHandlesCloudEventsTypeEtagFallbackAndUnmappedContainer()
    {
        const string cloudEvent = """
                                  {
                                    "id": "ce-1",
                                    "type": "Microsoft.Storage.BlobCreated",
                                    "data": {
                                      "url": "https://acct.blob.core.windows.net/raw/item.bin",
                                      "eTag": "0x8D",
                                      "contentLength": 12
                                    }
                                  }
                                  """;

        var okUnmapped = AzureBlobCreatedStorageEventParser.TryParse(
            cloudEvent,
            defaultStoreName: null,
            containerStoreMappings: null,
            out _,
            out var err);
        okUnmapped.Should().BeFalse();
        err.Should().Contain("raw");

        var okDefault = AzureBlobCreatedStorageEventParser.TryParse(
            cloudEvent,
            defaultStoreName: "az-default",
            containerStoreMappings: null,
            out var evt,
            out _);
        okDefault.Should().BeTrue();
        evt!.VersionId.Should().Be("0x8D");
        evt.StoreName.Should().Be("az-default");
    }

    [Fact]
    public void GcsParserCoversNumericFieldsFallbackAttributesInvalidJsonAndUnmappedBucket()
    {
        // Numeric generation and numeric size in JSON without attributes
        const string numericPayload = """
                                      {
                                        "id": "gcs-num-1",
                                        "bucket": "my-gcs-bucket",
                                        "name": "folder/doc.bin",
                                        "generation": 987654321,
                                        "size": 2048
                                      }
                                      """;
        var okNum = GcsObjectFinalizeStorageEventParser.TryParseEvent(
            numericPayload,
            attributes: null,
            defaultStoreName: "gcs-def",
            bucketStoreMappings: null,
            out var evtNum,
            out _);
        okNum.Should().BeTrue();
        evtNum!.VersionId.Should().Be("987654321");
        evtNum.ContentLength.Should().Be(2048);

        // Unmapped bucket fails
        var okUnmapped = GcsObjectFinalizeStorageEventParser.TryParseEvent(
            numericPayload,
            attributes: null,
            defaultStoreName: null,
            bucketStoreMappings: null,
            out _,
            out var unmappedErr);
        okUnmapped.Should().BeFalse();
        unmappedErr.Should().Contain("my-gcs-bucket");

        // Invalid JSON with missing attributes fails
        var okBadJsonNoAttr = GcsObjectFinalizeStorageEventParser.TryParseEvent(
            "{not-json",
            attributes: null,
            defaultStoreName: "gcs-def",
            bucketStoreMappings: null,
            out _,
            out var badErr);
        okBadJsonNoAttr.Should().BeFalse();
        badErr.Should().Contain("Invalid GCS");

        // Invalid JSON when bucketId and objectId attributes are present still succeeds
        var attrs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bucketId"] = "attr-bucket",
            ["objectId"] = "attr/obj.bin",
            ["objectGeneration"] = "42",
            ["notificationConfig"] = "cfg-1",
        };
        var okBadJsonWithAttr = GcsObjectFinalizeStorageEventParser.TryParseEvent(
            "{not-json",
            attrs,
            defaultStoreName: "gcs-def",
            bucketStoreMappings: null,
            out var evtAttr,
            out _);
        okBadJsonWithAttr.Should().BeTrue();
        evtAttr!.ContainerOrBucketName.Should().Be("attr-bucket");
        evtAttr.ObjectKey.Should().Be("attr/obj.bin");
        evtAttr.VersionId.Should().Be("42");

        // Empty payload & no attributes fails
        var okEmpty = GcsObjectFinalizeStorageEventParser.TryParseEvent(
            string.Empty,
            attributes: null,
            defaultStoreName: "gcs-def",
            bucketStoreMappings: null,
            out _,
            out var emptyErr);
        okEmpty.Should().BeFalse();
        emptyErr.Should().Contain("missing required bucket");
    }
}

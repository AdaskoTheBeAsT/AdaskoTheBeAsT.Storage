using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Abstractions.Test;

public sealed class StorageEventParserTests
{
    [Fact]
    public void AzureBlobCreatedEventArrayShouldParseNormalizedEvent()
    {
        const string payload = """
                               [
                                 {
                                   "id": "evt-az-1",
                                   "eventType": "Microsoft.Storage.BlobCreated",
                                   "data": {
                                     "url": "https://acct.blob.core.windows.net/quarantine/folder/sample%20file.pdf",
                                     "versionId": "2026-12-08T10:00:00Z",
                                     "contentLength": 4096
                                   }
                                 }
                               ]
                               """;
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["quarantine"] = "az-quarantine",
        };

        var ok = AzureBlobCreatedStorageEventParser.TryParse(
            payload,
            defaultStoreName: null,
            mappings,
            out var evt,
            out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        evt.Should().NotBeNull();
        evt.Provider.Should().Be(StorageEventProvider.AzureBlob);
        evt.EventId.Should().Be("evt-az-1");
        evt.StoreName.Should().Be("az-quarantine");
        evt.ContainerOrBucketName.Should().Be("quarantine");
        evt.ObjectKey.Should().Be("folder/sample file.pdf");
        evt.VersionId.Should().Be("2026-12-08T10:00:00Z");
        evt.ContentLength.Should().Be(4096);
    }

    [Fact]
    public void AwsS3SnsWrappedRecordShouldUnwrapAndDecodeKey()
    {
        const string s3Json = """
                              {
                                "Records": [
                                  {
                                    "eventName": "ObjectCreated:Put",
                                    "s3": {
                                      "bucket": { "name": "uploads-bucket" },
                                      "object": {
                                        "key": "incoming/report+2026%2F12.bin",
                                        "size": 1024,
                                        "versionId": "v-s3-42",
                                        "sequencer": "seq-001"
                                      }
                                    }
                                  }
                                ]
                              }
                              """;
        var snsPayload = System.Text.Json.JsonSerializer.Serialize(
            new
            {
                Type = "Notification",
                Message = s3Json,
            });

        var ok = StorageEventParser.TryParseAny(
            snsPayload,
            attributes: null,
            defaultStoreName: "s3-default",
            containerOrBucketStoreMappings: null,
            out var evt,
            out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        evt.Should().NotBeNull();
        evt.Provider.Should().Be(StorageEventProvider.AwsS3);
        evt.EventId.Should().Be("seq-001");
        evt.StoreName.Should().Be("s3-default");
        evt.ContainerOrBucketName.Should().Be("uploads-bucket");
        evt.ObjectKey.Should().Be("incoming/report 2026/12.bin");
        evt.VersionId.Should().Be("v-s3-42");
        evt.ContentLength.Should().Be(1024);
    }

    [Fact]
    public void AwsEventBridgeS3ObjectCreatedShouldParseNormalizedEvent()
    {
        const string payload = """
                               {
                                 "id": "eb-99",
                                 "detail-type": "Object Created",
                                 "detail": {
                                   "bucket": { "name": "eb-bucket" },
                                   "object": {
                                     "key": "a/b.txt",
                                     "size": 55,
                                     "etag": "etag-1"
                                   }
                                 }
                               }
                               """;

        var ok = AwsS3StorageEventParser.TryParse(
            payload,
            defaultStoreName: "eb-store",
            bucketStoreMappings: null,
            out var evt,
            out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        evt.Should().NotBeNull();
        evt.EventId.Should().Be("eb-99");
        evt.ObjectKey.Should().Be("a/b.txt");
        evt.VersionId.Should().Be("etag-1");
        evt.ContentLength.Should().Be(55);
    }

    [Fact]
    public void GcsObjectFinalizeAttributesAndPayloadShouldParseNormalizedEvent()
    {
        const string payload = """
                               {
                                 "id": "gcs-obj-1",
                                 "bucket": "gcp-quarantine",
                                 "name": "tenant1/file.zip",
                                 "generation": "1733650000123",
                                 "size": "8192"
                               }
                               """;
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["eventType"] = "OBJECT_FINALIZE",
            ["bucketId"] = "gcp-quarantine",
            ["objectId"] = "tenant1/file.zip",
        };

        var ok = StorageEventParser.TryParseAny(
            payload,
            attributes,
            defaultStoreName: "gcs-store",
            containerOrBucketStoreMappings: null,
            out var evt,
            out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        evt.Should().NotBeNull();
        evt.Provider.Should().Be(StorageEventProvider.GoogleCloudStorage);
        evt.StoreName.Should().Be("gcs-store");
        evt.ContainerOrBucketName.Should().Be("gcp-quarantine");
        evt.ObjectKey.Should().Be("tenant1/file.zip");
        evt.VersionId.Should().Be("1733650000123");
        evt.ContentLength.Should().Be(8192);
    }

    [Fact]
    public void GcsUnsupportedEventTypeShouldFail()
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["eventType"] = "OBJECT_DELETE",
            ["bucketId"] = "gcp-quarantine",
            ["objectId"] = "a.bin",
        };

        var ok = GcsObjectFinalizeStorageEventParser.TryParseEvent(
            string.Empty,
            attributes,
            defaultStoreName: "gcs-store",
            bucketStoreMappings: null,
            out var evt,
            out var error);

        ok.Should().BeFalse();
        evt.Should().BeNull();
        error.Should().Contain("OBJECT_DELETE");
    }

    [Fact]
    public void UnknownPayloadShouldFailTryParseAny()
    {
        var ok = StorageEventParser.TryParseAny(
            "{\"hello\":\"world\"}",
            attributes: null,
            defaultStoreName: "store",
            containerOrBucketStoreMappings: null,
            out var evt,
            out var error);

        ok.Should().BeFalse();
        evt.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void CompositeStorageEventParserShouldInvokeCustomPluggableParserViaDi()
    {
        var services = new ServiceCollection();
        services.AddStorageCore();
        services.AddSingleton<IStorageEventParser, StubCustomStorageEventParser>();

        using var provider = services.BuildServiceProvider();
        var composite = provider.GetRequiredService<ICompositeStorageEventParser>();

        var ok = composite.TryParseAny(
            "{\"custom\":\"r2-event\"}",
            attributes: null,
            defaultStoreName: "r2-store",
            containerOrBucketStoreMappings: null,
            out var evt,
            out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        evt.Should().NotBeNull();
        evt.StoreName.Should().Be("r2-store");
        evt.ObjectKey.Should().Be("custom/key.bin");
    }

    private sealed class StubCustomStorageEventParser : IStorageEventParser
    {
        public StorageEventProvider Provider => StorageEventProvider.AwsS3;

        public bool TryParse(
            string payload,
            IReadOnlyDictionary<string, string>? attributes,
            string? defaultStoreName,
            IReadOnlyDictionary<string, string>? containerOrBucketStoreMappings,
            [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
            out string? errorReason)
        {
            if (payload.Contains("\"custom\"", StringComparison.Ordinal))
            {
                storageEvent = new StorageObjectEvent
                {
                    Provider = Provider,
                    StoreName = defaultStoreName ?? "custom",
                    ContainerOrBucketName = "bucket",
                    ObjectKey = "custom/key.bin",
                };
                errorReason = null;
                return true;
            }

            storageEvent = null;
            errorReason = "Not custom.";
            return false;
        }
    }
}

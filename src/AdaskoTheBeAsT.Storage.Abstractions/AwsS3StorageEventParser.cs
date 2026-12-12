using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Pure-JSON parser for Amazon S3 Event Notifications (<c>Records[].s3</c>) and EventBridge S3
/// <c>Object Created</c> events (including optional SNS notification wrappers) into normalized
/// <see cref="StorageObjectEvent"/> instances.
/// </summary>
public sealed class AwsS3StorageEventParser : IStorageEventParser
{
    public static AwsS3StorageEventParser Instance { get; } = new();

    public StorageEventProvider Provider => StorageEventProvider.AwsS3;

    public static string UnwrapSnsNotificationEnvelope(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return payload;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && string.Equals(
                    StorageEventJsonHelper.GetOptionalString(root, "Type"),
                    "Notification",
                    StringComparison.OrdinalIgnoreCase))
            {
                var inner = StorageEventJsonHelper.GetOptionalString(root, "Message");
                if (!string.IsNullOrWhiteSpace(inner))
                {
                    return inner;
                }
            }
        }
        catch (JsonException)
        {
            return payload;
        }

        return payload;
    }

    public static string DecodeS3ObjectKey(string rawKey)
    {
        ArgumentNullException.ThrowIfNull(rawKey);
        return Uri.UnescapeDataString(rawKey.Replace('+', ' '));
    }

    public static bool TryParse(
        string payload,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? bucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason)
    {
        storageEvent = null;
        if (string.IsNullOrWhiteSpace(payload))
        {
            errorReason = "AWS S3 event payload is empty.";
            return false;
        }

        var effectivePayload = UnwrapSnsNotificationEnvelope(payload);

        try
        {
            using var doc = JsonDocument.Parse(effectivePayload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorReason = "S3 event payload must be a JSON object.";
                return false;
            }

            if (root.TryGetProperty("Records", out var records)
                && records.ValueKind == JsonValueKind.Array)
            {
                return TryParseS3RecordsEvent(
                    records,
                    defaultStoreName,
                    bucketStoreMappings,
                    out storageEvent,
                    out errorReason);
            }

            if (root.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.Object)
            {
                return TryParseEventBridgeS3Event(
                    root,
                    detail,
                    defaultStoreName,
                    bucketStoreMappings,
                    out storageEvent,
                    out errorReason);
            }

            errorReason = "AWS event payload did not match S3 Event Notification or EventBridge S3 format.";
            return false;
        }
        catch (JsonException ex)
        {
            errorReason = $"Invalid S3 event JSON payload: {ex.Message}";
            return false;
        }
    }

    public bool TryParse(
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerOrBucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason) =>
        TryParse(payload, defaultStoreName, containerOrBucketStoreMappings, out storageEvent, out errorReason);

    private static bool TryExtractS3Record(
        JsonElement records,
        out JsonElement bucket,
        out JsonElement obj,
        out string? errorReason)
    {
        bucket = default;
        obj = default;
        using var enumerator = records.EnumerateArray();
        if (!enumerator.MoveNext()
            || enumerator.Current.ValueKind != JsonValueKind.Object)
        {
            errorReason = "S3 event 'Records' array is empty.";
            return false;
        }

        var record = enumerator.Current;
        var eventName = StorageEventJsonHelper.GetOptionalString(record, "eventName");
        if (eventName?.StartsWith("ObjectCreated:", StringComparison.OrdinalIgnoreCase) == false)
        {
            errorReason = $"Unsupported S3 eventName '{eventName}'. Expected 'ObjectCreated:*'.";
            return false;
        }

        if (!record.TryGetProperty("s3", out var s3)
            || s3.ValueKind != JsonValueKind.Object
            || !s3.TryGetProperty(nameof(bucket), out bucket)
            || bucket.ValueKind != JsonValueKind.Object
            || !s3.TryGetProperty("object", out obj)
            || obj.ValueKind != JsonValueKind.Object)
        {
            errorReason = "S3 event record is missing required 's3.bucket' or 's3.object' fields.";
            return false;
        }

        errorReason = null;
        return true;
    }

    private static bool TryParseS3RecordsEvent(
        JsonElement records,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? bucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason)
    {
        storageEvent = null;
        if (!TryExtractS3Record(records, out var bucket, out var obj, out errorReason))
        {
            return false;
        }

        var versionId = StorageEventJsonHelper.GetOptionalString(obj, "versionId")
                        ?? StorageEventJsonHelper.GetOptionalString(obj, "eTag");
        var context = new S3EventBuildContext(
            EventId: StorageEventJsonHelper.GetOptionalString(obj, "sequencer"),
            VersionId: versionId,
            DecodeKey: true,
            MissingFieldsMessage: "S3 event record is missing bucket name or object key.",
            DefaultStoreName: defaultStoreName,
            BucketStoreMappings: bucketStoreMappings);
        return TryBuildS3StorageEvent(bucket, obj, context, out storageEvent, out errorReason);
    }

    private static bool TryParseEventBridgeS3Event(
        JsonElement root,
        JsonElement detail,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? bucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason)
    {
        storageEvent = null;
        var detailType = StorageEventJsonHelper.GetOptionalString(root, "detail-type");
        if (!string.Equals(detailType, "Object Created", StringComparison.OrdinalIgnoreCase))
        {
            errorReason =
                $"Unsupported EventBridge detail-type '{detailType ?? "(missing)"}'. Expected 'Object Created'.";
            return false;
        }

        if (!detail.TryGetProperty("bucket", out var bucket)
            || bucket.ValueKind != JsonValueKind.Object
            || !detail.TryGetProperty("object", out var obj)
            || obj.ValueKind != JsonValueKind.Object)
        {
            errorReason = "EventBridge S3 event is missing 'detail.bucket' or 'detail.object'.";
            return false;
        }

        var versionId = StorageEventJsonHelper.GetOptionalString(obj, "version-id")
                        ?? StorageEventJsonHelper.GetOptionalString(obj, "etag");
        var context = new S3EventBuildContext(
            EventId: StorageEventJsonHelper.GetOptionalString(root, "id"),
            VersionId: versionId,
            DecodeKey: false,
            MissingFieldsMessage: "EventBridge S3 event is missing bucket name or object key.",
            DefaultStoreName: defaultStoreName,
            BucketStoreMappings: bucketStoreMappings);
        return TryBuildS3StorageEvent(bucket, obj, context, out storageEvent, out errorReason);
    }

    private static bool TryBuildS3StorageEvent(
        JsonElement bucket,
        JsonElement obj,
        S3EventBuildContext context,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason)
    {
        storageEvent = null;
        var bucketName = StorageEventJsonHelper.GetOptionalString(bucket, "name");
        var rawKey = StorageEventJsonHelper.GetOptionalString(obj, "key");
        if (string.IsNullOrWhiteSpace(bucketName)
            || string.IsNullOrWhiteSpace(rawKey))
        {
            errorReason = context.MissingFieldsMessage;
            return false;
        }

        var storeName = StorageEventJsonHelper.ResolveStoreName(
            bucketName,
            context.DefaultStoreName,
            context.BucketStoreMappings);
        if (string.IsNullOrWhiteSpace(storeName))
        {
            errorReason = $"Amazon S3 bucket '{bucketName}' is not mapped to an allowlisted StoreName.";
            return false;
        }

        storageEvent = new StorageObjectEvent
        {
            Provider = StorageEventProvider.AwsS3,
            EventId = context.EventId,
            StoreName = storeName,
            ContainerOrBucketName = bucketName,
            ObjectKey = context.DecodeKey ? DecodeS3ObjectKey(rawKey) : rawKey,
            VersionId = context.VersionId,
            ContentLength = StorageEventJsonHelper.GetOptionalInt64(obj, "size"),
        };
        errorReason = null;
        return true;
    }

    private readonly record struct S3EventBuildContext(
        string? EventId,
        string? VersionId,
        bool DecodeKey,
        string MissingFieldsMessage,
        string? DefaultStoreName,
        IReadOnlyDictionary<string, string>? BucketStoreMappings);
}

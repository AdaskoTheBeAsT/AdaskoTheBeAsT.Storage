using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Pure-JSON parser for Google Cloud Storage Pub/Sub <c>OBJECT_FINALIZE</c> notification messages
/// into normalized <see cref="StorageObjectEvent"/> instances.
/// </summary>
public sealed class GcsObjectFinalizeStorageEventParser : IStorageEventParser
{
    public static GcsObjectFinalizeStorageEventParser Instance { get; } = new();

    public StorageEventProvider Provider => StorageEventProvider.GoogleCloudStorage;

    public static bool TryParseEvent(
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? bucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason)
    {
        storageEvent = null;

        var eventType = GetAttribute(attributes, "eventType");
        if (eventType is not null
            && !string.Equals(eventType, "OBJECT_FINALIZE", StringComparison.OrdinalIgnoreCase))
        {
            errorReason = $"Unsupported GCS Pub/Sub eventType '{eventType}'. Expected 'OBJECT_FINALIZE'.";
            return false;
        }

        var bucketName = GetAttribute(attributes, "bucketId");
        var objectKey = GetAttribute(attributes, "objectId");
        var objectGeneration = GetAttribute(attributes, "objectGeneration");
        var notificationId = GetAttribute(attributes, "notificationConfig");

        if (!TryEnrichFromJsonPayload(
                payload,
                ref bucketName,
                ref objectKey,
                ref objectGeneration,
                ref notificationId,
                out var objectSize,
                out errorReason))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(bucketName)
            || string.IsNullOrWhiteSpace(objectKey))
        {
            errorReason = "GCS notification is missing required bucket or object name.";
            return false;
        }

        var storeName = StorageEventJsonHelper.ResolveStoreName(bucketName, defaultStoreName, bucketStoreMappings);
        if (string.IsNullOrWhiteSpace(storeName))
        {
            errorReason = $"Google Cloud Storage bucket '{bucketName}' is not mapped to an allowlisted StoreName.";
            return false;
        }

        storageEvent = new StorageObjectEvent
        {
            Provider = StorageEventProvider.GoogleCloudStorage,
            EventId = notificationId,
            StoreName = storeName,
            ContainerOrBucketName = bucketName,
            ObjectKey = objectKey,
            VersionId = objectGeneration,
            ContentLength = objectSize,
        };
        errorReason = null;
        return true;
    }

    public bool TryParse(
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerOrBucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason) =>
        TryParseEvent(
            payload,
            attributes,
            defaultStoreName,
            containerOrBucketStoreMappings,
            out storageEvent,
            out errorReason);

    private static bool TryEnrichFromJsonPayload(
        string payload,
        ref string? bucketName,
        ref string? objectKey,
        ref string? objectGeneration,
        ref string? notificationId,
        out long? objectSize,
        out string? errorReason)
    {
        objectSize = null;
        errorReason = null;
        if (string.IsNullOrWhiteSpace(payload))
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                bucketName ??= StorageEventJsonHelper.GetOptionalString(root, "bucket");
                objectKey ??= StorageEventJsonHelper.GetOptionalString(root, "name");
                objectGeneration ??= StorageEventJsonHelper.GetOptionalStringOrNumber(root, "generation");
                objectSize = StorageEventJsonHelper.GetOptionalInt64OrNumericString(root, "size");
                notificationId ??= StorageEventJsonHelper.GetOptionalString(root, "id");
            }

            return true;
        }
        catch (JsonException ex)
        {
            if (string.IsNullOrWhiteSpace(bucketName)
                || string.IsNullOrWhiteSpace(objectKey))
            {
                errorReason = $"Invalid GCS notification JSON payload: {ex.Message}";
                return false;
            }

            return true;
        }
    }

    private static string? GetAttribute(
        IReadOnlyDictionary<string, string>? attributes,
        string key)
    {
        if (attributes is null
            || !attributes.TryGetValue(key, out var value))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

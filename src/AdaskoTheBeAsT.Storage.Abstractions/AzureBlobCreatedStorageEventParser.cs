using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Pure-JSON parser for Azure Event Grid <c>Microsoft.Storage.BlobCreated</c> notifications
/// (Event Grid schema or CloudEvents) into normalized <see cref="StorageObjectEvent"/> instances.
/// </summary>
public sealed class AzureBlobCreatedStorageEventParser : IStorageEventParser
{
    private const string BlobCreatedEventType = "Microsoft.Storage.BlobCreated";

    public static AzureBlobCreatedStorageEventParser Instance { get; } = new();

    public StorageEventProvider Provider => StorageEventProvider.AzureBlob;

    public static bool TryParse(
        string payload,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason)
    {
        storageEvent = null;
        if (string.IsNullOrWhiteSpace(payload))
        {
            errorReason = "Azure Event Grid message payload is empty.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var eventElement = root.ValueKind == JsonValueKind.Array
                ? ExtractFirstArrayElement(root)
                : root;

            if (eventElement is null
                || eventElement.Value.ValueKind != JsonValueKind.Object)
            {
                errorReason = "Event Grid payload must be a JSON object or non-empty JSON array.";
                return false;
            }

            return TryExtractBlobCreatedEvent(
                eventElement.Value,
                defaultStoreName,
                containerStoreMappings,
                out storageEvent,
                out errorReason);
        }
        catch (JsonException ex)
        {
            errorReason = $"Invalid Event Grid JSON payload: {ex.Message}";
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

    private static JsonElement? ExtractFirstArrayElement(JsonElement arrayElement)
    {
        using var enumerator = arrayElement.EnumerateArray();
        return enumerator.MoveNext() ? enumerator.Current : null;
    }

    private static bool TryExtractBlobCreatedEvent(
        JsonElement eventElement,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason)
    {
        storageEvent = null;
        var eventType = StorageEventJsonHelper.GetOptionalString(eventElement, "eventType")
                        ?? StorageEventJsonHelper.GetOptionalString(eventElement, "type");
        if (!string.Equals(eventType, BlobCreatedEventType, StringComparison.OrdinalIgnoreCase))
        {
            errorReason =
                $"Unsupported Azure event type '{eventType ?? "(missing)"}'. Expected '{BlobCreatedEventType}'.";
            return false;
        }

        if (!eventElement.TryGetProperty("data", out var dataElement)
            || dataElement.ValueKind != JsonValueKind.Object)
        {
            errorReason = "Event Grid BlobCreated event is missing required 'data' object.";
            return false;
        }

        var blobUrl = StorageEventJsonHelper.GetOptionalString(dataElement, "url");
        if (!TryExtractContainerAndBlobKey(blobUrl, out var containerName, out var objectKey))
        {
            errorReason = "Event Grid BlobCreated event is missing a valid blob URL containing container and key.";
            return false;
        }

        var storeName = StorageEventJsonHelper.ResolveStoreName(
            containerName,
            defaultStoreName,
            containerStoreMappings);
        if (string.IsNullOrWhiteSpace(storeName))
        {
            errorReason = $"Azure Blob container '{containerName}' is not mapped to an allowlisted StoreName.";
            return false;
        }

        storageEvent = new StorageObjectEvent
        {
            Provider = StorageEventProvider.AzureBlob,
            EventId = StorageEventJsonHelper.GetOptionalString(eventElement, "id"),
            StoreName = storeName,
            ContainerOrBucketName = containerName,
            ObjectKey = objectKey,
            VersionId = StorageEventJsonHelper.GetOptionalString(dataElement, "versionId")
                        ?? StorageEventJsonHelper.GetOptionalString(dataElement, "eTag"),
            ContentLength = StorageEventJsonHelper.GetOptionalInt64(dataElement, "contentLength"),
        };
        errorReason = null;
        return true;
    }

    private static bool TryExtractContainerAndBlobKey(
        string? blobUrl,
        out string containerName,
        out string objectKey)
    {
        containerName = string.Empty;
        objectKey = string.Empty;

        if (string.IsNullOrWhiteSpace(blobUrl)
            || !Uri.TryCreate(blobUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        var trimmedPath = uri.AbsolutePath.TrimStart('/');
        var firstSlash = trimmedPath.IndexOf('/', StringComparison.Ordinal);
        if (firstSlash <= 0
            || firstSlash >= trimmedPath.Length - 1)
        {
            return false;
        }

        containerName = Uri.UnescapeDataString(trimmedPath[..firstSlash]);
        objectKey = Uri.UnescapeDataString(trimmedPath[(firstSlash + 1)..]);
        return !string.IsNullOrWhiteSpace(containerName) && !string.IsNullOrWhiteSpace(objectKey);
    }
}

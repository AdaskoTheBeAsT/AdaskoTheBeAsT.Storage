using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Auto-detecting facade that parses cloud storage notifications from Azure Event Grid,
/// Amazon S3 / EventBridge (with optional SNS envelope), Google Cloud Storage Pub/Sub,
/// or any caller-supplied <see cref="IStorageEventParser"/> list.
/// </summary>
public static class StorageEventParser
{
    /// <summary>Built-in storage notification parsers in default auto-detection order.</summary>
    public static IReadOnlyList<IStorageEventParser> DefaultParsers { get; } =
    [
        AzureBlobCreatedStorageEventParser.Instance,
        AwsS3StorageEventParser.Instance,
        GcsObjectFinalizeStorageEventParser.Instance,
    ];

    public static bool TryParseAny(
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerOrBucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason) =>
        TryParseAny(
            DefaultParsers,
            payload,
            attributes,
            defaultStoreName,
            containerOrBucketStoreMappings,
            out storageEvent,
            out errorReason);

    public static bool TryParseAny(
        IEnumerable<IStorageEventParser> parsers,
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerOrBucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason)
    {
        ArgumentNullException.ThrowIfNull(parsers);

        var unwrapped = AwsS3StorageEventParser.UnwrapSnsNotificationEnvelope(payload);
        foreach (var parser in parsers)
        {
            if (parser is null)
            {
                continue;
            }

            if (parser.TryParse(
                    unwrapped,
                    attributes,
                    defaultStoreName,
                    containerOrBucketStoreMappings,
                    out storageEvent,
                    out _))
            {
                errorReason = null;
                return true;
            }
        }

        storageEvent = null;
        errorReason = string.IsNullOrWhiteSpace(payload)
            ? "Storage event message payload is empty."
            : "Message payload did not match any registered storage event parser format.";
        return false;
    }
}

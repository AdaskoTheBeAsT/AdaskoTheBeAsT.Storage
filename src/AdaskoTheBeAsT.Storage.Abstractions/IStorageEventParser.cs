using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Pure-JSON parser contract for normalizing cloud storage object notifications into <see cref="StorageObjectEvent"/>.
/// </summary>
public interface IStorageEventParser
{
    /// <summary>
    /// Gets the cloud storage provider handled by this parser.
    /// </summary>
    StorageEventProvider Provider { get; }

    /// <summary>
    /// Attempts to parse a cloud storage notification payload (and optional broker attributes/headers)
    /// into a normalized <see cref="StorageObjectEvent"/>.
    /// </summary>
    /// <param name="payload">Raw JSON notification payload.</param>
    /// <param name="attributes">Optional broker message attributes/headers (used by GCS Pub/Sub).</param>
    /// <param name="defaultStoreName">Optional fallback store name when no container/bucket mapping matches.</param>
    /// <param name="containerOrBucketStoreMappings">Optional case-insensitive container/bucket-to-store mapping.</param>
    /// <param name="storageEvent">The parsed normalized storage event when this method returns <see langword="true"/>.</param>
    /// <param name="errorReason">A human-readable diagnostic reason when parsing fails.</param>
    /// <returns><see langword="true"/> if parsing succeeded; otherwise <see langword="false"/>.</returns>
    bool TryParse(
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerOrBucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason);
}

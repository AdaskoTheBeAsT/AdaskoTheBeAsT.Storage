using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Composable facade that tries an ordered set of pluggable <see cref="IStorageEventParser"/> implementations.
/// </summary>
public interface ICompositeStorageEventParser
{
    bool TryParseAny(
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerOrBucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason);
}

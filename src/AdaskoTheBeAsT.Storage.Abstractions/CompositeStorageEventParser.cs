using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Default <see cref="ICompositeStorageEventParser"/> delegating to registered <see cref="IStorageEventParser"/> strategies (OCP).
/// </summary>
public sealed class CompositeStorageEventParser : ICompositeStorageEventParser
{
    private readonly IStorageEventParser[] _parsers;

    public CompositeStorageEventParser(IEnumerable<IStorageEventParser> parsers)
    {
        ArgumentNullException.ThrowIfNull(parsers);
        _parsers = parsers.Where(static p => p is not null).ToArray();
    }

    public bool TryParseAny(
        string payload,
        IReadOnlyDictionary<string, string>? attributes,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? containerOrBucketStoreMappings,
        [NotNullWhen(true)] out StorageObjectEvent? storageEvent,
        out string? errorReason) =>
        StorageEventParser.TryParseAny(
            _parsers,
            payload,
            attributes,
            defaultStoreName,
            containerOrBucketStoreMappings,
            out storageEvent,
            out errorReason);
}

using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Normalized metadata for an object stored in a storage backend.</summary>
public sealed record StorageObjectMetadata(
    string StoreName,
    string ObjectKey,
    long? Length = null,
    string? ContentType = null,
    string? Version = null,
    DateTimeOffset? LastModified = null,
    string? Sha256 = null,
    IReadOnlyDictionary<string, string>? CustomMetadata = null);

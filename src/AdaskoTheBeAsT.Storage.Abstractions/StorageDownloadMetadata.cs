using System;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Metadata captured after streaming an object to a destination stream.</summary>
public sealed record StorageDownloadMetadata(
    long? Length,
    string? ContentType,
    string? Version,
    DateTimeOffset? LastModified,
    StorageContentRange? ContentRange,
    bool SupportsRange,
    long BytesCopied);

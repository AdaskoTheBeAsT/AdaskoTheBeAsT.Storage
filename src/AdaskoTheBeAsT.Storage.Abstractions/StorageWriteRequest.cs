using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Parameters for writing an object stream to storage.</summary>
public sealed record StorageWriteRequest(
    string ObjectKey,
    string ContentType,
    long Length,
    bool Overwrite = false,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ObjectKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(ContentType);
        ArgumentOutOfRangeException.ThrowIfNegative(Length);
    }
}

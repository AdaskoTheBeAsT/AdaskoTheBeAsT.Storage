using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Parameters for opening a streaming read from storage.</summary>
public sealed record StorageReadRequest(
    string ObjectKey,
    StorageByteRange? Range = null,
    string? IfMatch = null)
{
    public IReadOnlyList<StorageTargetWriteReceipt>? Targets { get; init; }

    public bool MatchTargetVersion { get; init; }

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ObjectKey);
        Range?.Validate();
        if (IfMatch is not null
            && (string.IsNullOrWhiteSpace(IfMatch)
                || IfMatch.Contains('\r', StringComparison.Ordinal)
                || IfMatch.Contains('\n', StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                "ETag precondition must be non-empty and cannot contain line breaks.",
                nameof(IfMatch));
        }
    }
}

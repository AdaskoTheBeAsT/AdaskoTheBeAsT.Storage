using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Confirmed receipt returned after writing an object to storage.</summary>
public sealed record StorageWriteReceipt(
    string Id,
    string? Version = null)
{
    public IReadOnlyList<StorageTargetWriteReceipt>? Targets { get; init; }

    public StorageWriteReceipt? GetTargetReceipt(string targetName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        if (Targets is null)
        {
            return null;
        }

        for (var i = 0; i < Targets.Count; i++)
        {
            if (Targets[i].Succeeded
                && string.Equals(Targets[i].TargetName, targetName, StringComparison.Ordinal))
            {
                return Targets[i].Receipt;
            }
        }

        return null;
    }
}

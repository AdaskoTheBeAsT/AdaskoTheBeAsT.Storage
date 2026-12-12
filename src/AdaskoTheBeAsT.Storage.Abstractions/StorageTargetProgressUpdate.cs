using System;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Per-target storage transfer progress emitted alongside the aggregated average byte count.</summary>
public sealed record StorageTargetProgressUpdate(
    string TargetName,
    StorageTargetStatus Status,
    long Bytes,
    long TotalBytes,
    long AggregatedAverageBytes,
    string? Error = null)
{
    public int? Percentage => CalculatePercentage(Bytes, TotalBytes);

    public int? AggregatedAveragePercentage => CalculatePercentage(AggregatedAverageBytes, TotalBytes);

    public static int? CalculatePercentage(
        long? byteCount,
        long? totalBytes) =>
        byteCount is >= 0 and var bytes && totalBytes is > 0 and var total && bytes <= total
            ? (int)((Int128)bytes * 100 / total)
            : null;
}

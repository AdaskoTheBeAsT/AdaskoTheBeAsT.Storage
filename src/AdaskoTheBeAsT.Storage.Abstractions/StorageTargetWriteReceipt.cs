namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Per-target outcome recorded when writing an object via a composite storage target.</summary>
public sealed record StorageTargetWriteReceipt(
    string TargetName,
    bool Succeeded,
    StorageWriteReceipt? Receipt = null,
    string? Error = null);

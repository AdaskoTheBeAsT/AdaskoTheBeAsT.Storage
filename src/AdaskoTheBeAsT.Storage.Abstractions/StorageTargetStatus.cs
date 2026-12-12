namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Transfer status of an individual target inside <see cref="CompositeWriteStorage"/>.</summary>
public enum StorageTargetStatus
{
    InProgress,
    Completed,
    Failed,
}

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Controls whether composite storage operations execute sequentially or in parallel.</summary>
public enum StorageExecutionMode
{
    Sequential,
    Parallel,
}

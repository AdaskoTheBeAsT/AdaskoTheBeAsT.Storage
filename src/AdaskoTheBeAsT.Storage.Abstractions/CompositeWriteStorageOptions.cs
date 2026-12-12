using System;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Options for <see cref="CompositeWriteStorage"/>.</summary>
public sealed class CompositeWriteStorageOptions
{
    public string StoreName { get; init; } = "composite-write";

    public StorageExecutionMode ExecutionMode { get; init; } = StorageExecutionMode.Sequential;

    public StorageWritePolicy WritePolicy { get; init; } = StorageWritePolicy.AllMustSucceed;

    public int? MinimumSucceededTargets { get; init; }

    public TimeSpan RollbackTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public Action<StorageTargetWriteFailure>? OnTargetFailure { get; init; }
}

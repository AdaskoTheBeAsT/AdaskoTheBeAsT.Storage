using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Options for <see cref="CompositeReadStorage"/>.</summary>
public sealed class CompositeReadStorageOptions
{
    public static IReadOnlySet<StorageError> DefaultFailoverErrors { get; } =
        new HashSet<StorageError>([StorageError.Unavailable, StorageError.NotFound]);

    public string StoreName { get; init; } = "composite-read";

    public IReadOnlySet<StorageError> FailoverErrors { get; init; } = DefaultFailoverErrors;

    public bool FailoverOnUnexpectedException { get; init; } = true;

    public Action<StorageTargetReadFailover>? OnFailover { get; init; }
}

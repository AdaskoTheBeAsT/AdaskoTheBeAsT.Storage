namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Named write storage target participating in a <see cref="CompositeWriteStorage"/>.</summary>
public sealed record WriteStorageTarget(
    string Name,
    IWriteStorage Storage,
    bool IsPrimary = false);

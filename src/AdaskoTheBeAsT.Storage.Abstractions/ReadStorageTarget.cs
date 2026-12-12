namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Named read storage target participating in a <see cref="CompositeReadStorage"/>.</summary>
public sealed record ReadStorageTarget(
    string Name,
    IReadStorage Storage);

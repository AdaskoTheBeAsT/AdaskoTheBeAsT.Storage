namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Opt-in capability for local filesystem stores that can expose a canonical jailed local file path.
/// Remote or network-mounted stores must not implement this interface or must return <see langword="false"/>.
/// </summary>
public interface ILocalFileStorage : IReadStorage
{
    bool SupportsDirectLocalPath { get; }

    bool TryResolveTrustedLocalPath(
        string objectKey,
        out string fullPath);
}

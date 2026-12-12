namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Base identity contract implemented by every named storage backend.</summary>
public interface IStorageStore
{
    string StoreName { get; }

    string ProviderName { get; }
}

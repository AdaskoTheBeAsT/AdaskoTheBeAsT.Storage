using System.Collections.Generic;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Resolves allowlisted named storage backends and their segregated capabilities.</summary>
public interface IStorageStoreResolver
{
    IReadOnlyCollection<string> StoreNames { get; }

    IStorageStore Resolve(string storeName);

    bool TryResolve(
        string storeName,
        out IStorageStore? store);

    IReadStorage ResolveRead(string storeName);

    IWriteStorage ResolveWrite(string storeName);

    TStorage? TryResolveCapability<TStorage>(string storeName)
        where TStorage : class, IStorageStore;
}

using System;
using System.Collections.Generic;
using System.Globalization;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Default in-memory allowlisted store resolver keyed by case-insensitive store name.</summary>
public sealed class StorageStoreResolver : IStorageStoreResolver
{
    private readonly Dictionary<string, IStorageStore> _stores;

    public StorageStoreResolver(IEnumerable<IStorageStore> stores)
    {
        ArgumentNullException.ThrowIfNull(stores);

        _stores = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var store in stores)
        {
            ArgumentNullException.ThrowIfNull(store);
            if (string.IsNullOrWhiteSpace(store.StoreName))
            {
                throw new ArgumentException("Storage store name cannot be null or whitespace.", nameof(stores));
            }

            if (!_stores.TryAdd(store.StoreName, store))
            {
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Duplicate storage store registration for '{store.StoreName}'."));
            }
        }
    }

    public IReadOnlyCollection<string> StoreNames => _stores.Keys;

    public IStorageStore Resolve(string storeName)
    {
        if (!TryResolve(storeName, out var store)
            || store is null)
        {
            throw new StorageStoreNotFoundException(storeName ?? string.Empty);
        }

        return store;
    }

    public bool TryResolve(
        string storeName,
        out IStorageStore? store)
    {
        if (string.IsNullOrWhiteSpace(storeName))
        {
            store = null;
            return false;
        }

        return _stores.TryGetValue(storeName, out store);
    }

    public IReadStorage ResolveRead(string storeName)
    {
        var store = Resolve(storeName);
        if (store is IReadStorage readStorage)
        {
            return readStorage;
        }

        throw new StorageException(
            StorageError.InvalidRequest,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Storage store '{store.StoreName}' does not support read operations."),
            storeName: store.StoreName);
    }

    public IWriteStorage ResolveWrite(string storeName)
    {
        var store = Resolve(storeName);
        if (store is IWriteStorage writeStorage)
        {
            return writeStorage;
        }

        throw new StorageException(
            StorageError.InvalidRequest,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Storage store '{store.StoreName}' does not support write operations."),
            storeName: store.StoreName);
    }

    public TStorage? TryResolveCapability<TStorage>(string storeName)
        where TStorage : class, IStorageStore =>
        TryResolve(storeName, out var store) ? store as TStorage : null;
}

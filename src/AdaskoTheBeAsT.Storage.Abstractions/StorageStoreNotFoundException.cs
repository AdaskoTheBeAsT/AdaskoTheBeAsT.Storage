using System;
using System.Globalization;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Thrown when a requested named storage store is not registered.</summary>
#pragma warning disable RCS1194 // Custom constructor takes storeName to populate StoreName and formatted message.
public sealed class StorageStoreNotFoundException : StorageException
{
    public StorageStoreNotFoundException()
    {
    }

    public StorageStoreNotFoundException(string storeName)
        : base(
            StorageError.NotFound,
            string.Create(CultureInfo.InvariantCulture, $"Storage store '{storeName}' is not registered."),
            storeName: storeName)
    {
    }

    public StorageStoreNotFoundException(
        string message,
        Exception? innerException)
        : base(StorageError.NotFound, message, innerException: innerException)
    {
    }
}
#pragma warning restore RCS1194

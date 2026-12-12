using System;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Represents a structured storage failure from any storage backend.</summary>
public class StorageException : Exception
{
    public StorageException()
    {
    }

    public StorageException(string message)
        : base(message)
    {
    }

    public StorageException(
        string message,
        Exception? innerException)
        : base(message, innerException)
    {
    }

    public StorageException(
        StorageError error,
        string message,
        string? storeName = null,
        string? objectKey = null,
        Exception? innerException = null,
        long? totalLength = null)
        : base(message, innerException)
    {
        Error = error;
        StoreName = storeName;
        ObjectKey = objectKey;
        TotalLength = totalLength;
    }

    public StorageError Error { get; }

    public string? StoreName { get; }

    public string? ObjectKey { get; }

    public long? TotalLength { get; }
}

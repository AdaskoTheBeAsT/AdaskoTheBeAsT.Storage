namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Categorized storage error codes returned across all providers.</summary>
public enum StorageError
{
    InvalidRequest,
    InvalidObjectKey,
    NotFound,
    AlreadyExists,
    PreconditionFailed,
    RangeNotSatisfiable,
    UnsupportedRange,
    Unauthorized,
    Unavailable,
    IoFailure,
}

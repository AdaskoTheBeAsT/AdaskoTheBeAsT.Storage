using System;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Request parameters for generating a time-limited direct upload URL.</summary>
public sealed record PresignedUploadRequest(
    string ObjectKey,
    TimeSpan ExpiresIn,
    string? ContentType = null,
    long? MaxBytes = null)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ObjectKey);
        if (ExpiresIn <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ExpiresIn), "ExpiresIn must be positive.");
        }

        if (MaxBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBytes), "MaxBytes must be positive when specified.");
        }
    }
}

using System;
using System.Runtime.InteropServices;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>An inclusive byte range request (RFC 9110) for partial streaming reads.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct StorageByteRange(
    long From,
    long? To = null)
{
    public long? Length => To.HasValue ? checked(To.Value - From + 1) : null;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(From);
        if (To.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(To.Value, From);
        }
    }
}

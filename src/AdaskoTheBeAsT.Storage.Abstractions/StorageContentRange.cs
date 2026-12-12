using System.Runtime.InteropServices;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Describes an inclusive byte range returned by storage alongside the complete object length.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct StorageContentRange(
    long From,
    long To,
    long TotalLength)
{
    public long Length => checked(To - From + 1);
}

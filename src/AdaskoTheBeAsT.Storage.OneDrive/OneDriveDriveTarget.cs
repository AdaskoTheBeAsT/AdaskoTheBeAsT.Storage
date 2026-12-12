using System;

namespace AdaskoTheBeAsT.Storage.OneDrive;

/// <summary>Identifies the Microsoft Graph OneDrive drive targeted by <see cref="OneDriveStorage"/>.</summary>
public sealed class OneDriveDriveTarget
{
    private OneDriveDriveTarget(string graphDriveRoot)
    {
        GraphDriveRoot = graphDriveRoot;
    }

    internal string GraphDriveRoot { get; }

    public static OneDriveDriveTarget Me() => new("me/drive");

    public static OneDriveDriveTarget User(string userIdOrUpn) =>
        new($"users/{EscapeSegment(userIdOrUpn, nameof(userIdOrUpn))}/drive");

    public static OneDriveDriveTarget Drive(string driveId) => new($"drives/{EscapeSegment(driveId, nameof(driveId))}");

    internal static string EscapeSegment(
        string value,
        string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be null or whitespace.", paramName);
        }

        if (string.Equals(value, ".", StringComparison.Ordinal)
            || string.Equals(value, "..", StringComparison.Ordinal)
            || value.Contains('/', StringComparison.Ordinal)
            || value.Contains('\\', StringComparison.Ordinal)
            || value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Expected a single non-relative path segment.", paramName);
        }

        return Uri.EscapeDataString(value);
    }
}

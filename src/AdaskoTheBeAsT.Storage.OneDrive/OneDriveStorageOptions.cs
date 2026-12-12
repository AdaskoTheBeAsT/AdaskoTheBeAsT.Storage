namespace AdaskoTheBeAsT.Storage.OneDrive;

/// <summary>Configuration options for <see cref="OneDriveStorage"/>.</summary>
public sealed class OneDriveStorageOptions
{
    public const string DefaultStoreName = "onedrive";

    /// <summary>Gets or sets the logical store name registered with <see cref="Abstractions.IStorageStoreResolver"/>.</summary>
    public string StoreName { get; set; } = DefaultStoreName;

    /// <summary>Gets or sets the Microsoft Graph drive target. Defaults to <see cref="OneDriveDriveTarget.Me"/>.</summary>
    public OneDriveDriveTarget Target { get; set; } = OneDriveDriveTarget.Me();

    /// <summary>Gets or sets an optional relative folder path inside the drive root.</summary>
    public string Folder { get; set; } = string.Empty;
}

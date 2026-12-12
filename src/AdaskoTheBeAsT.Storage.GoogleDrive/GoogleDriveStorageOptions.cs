namespace AdaskoTheBeAsT.Storage.GoogleDrive;

/// <summary>Configuration options for <see cref="GoogleDriveStorage"/>.</summary>
public sealed class GoogleDriveStorageOptions
{
    public const string DefaultStoreName = "google-drive";

    /// <summary>Gets or sets the logical store name registered with <see cref="Abstractions.IStorageStoreResolver"/>.</summary>
    public string StoreName { get; set; } = DefaultStoreName;

    /// <summary>Gets or sets the target Google Drive folder ID used for writes.</summary>
    public string FolderId { get; set; } = string.Empty;
}

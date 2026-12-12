namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Configuration options for <see cref="SharePointStorage"/>.</summary>
public sealed class SharePointStorageOptions
{
    public const string DefaultStoreName = "sharepoint";

    /// <summary>Gets or sets the logical store name registered with <see cref="Abstractions.IStorageStoreResolver"/>.</summary>
    public string StoreName { get; set; } = DefaultStoreName;

    /// <summary>Gets or sets an optional relative folder path inside the SharePoint document library root.</summary>
    public string Folder { get; set; } = string.Empty;
}

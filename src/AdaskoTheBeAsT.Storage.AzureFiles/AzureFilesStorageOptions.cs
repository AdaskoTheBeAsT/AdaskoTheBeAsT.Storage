namespace AdaskoTheBeAsT.Storage.AzureFiles;

/// <summary>Configuration options for <see cref="AzureFilesStorage"/>.</summary>
public sealed class AzureFilesStorageOptions
{
    public const string DefaultStoreName = "azure-files";

    /// <summary>Gets or sets the logical store name registered with <see cref="Abstractions.IStorageStoreResolver"/>.</summary>
    public string StoreName { get; set; } = DefaultStoreName;

    /// <summary>Gets or sets an optional relative directory prefix applied to all object keys.</summary>
    public string? KeyPrefix { get; set; }
}

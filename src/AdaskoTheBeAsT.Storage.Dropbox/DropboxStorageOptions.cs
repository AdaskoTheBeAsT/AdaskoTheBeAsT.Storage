using System;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Dropbox;

/// <summary>Configures a Dropbox storage backend.</summary>
public sealed class DropboxStorageOptions
{
    /// <summary>Gets or sets the logical store name registered with <c>IStorageStoreResolver</c> (defaults to <c>"dropbox"</c>).</summary>
    public string StoreName { get; set; } = "dropbox";

    /// <summary>Gets or sets the optional absolute Dropbox folder path (e.g. <c>"/Incoming"</c>, or empty string for app root).</summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>Gets or sets the async OAuth bearer access-token provider.</summary>
    public required Func<CancellationToken, ValueTask<string>> AccessTokenProvider { get; set; }
}

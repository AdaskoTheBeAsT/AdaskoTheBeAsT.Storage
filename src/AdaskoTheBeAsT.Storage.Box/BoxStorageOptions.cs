using System;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Box;

/// <summary>Configures a Box storage backend.</summary>
public sealed class BoxStorageOptions
{
    public const long DefaultChunkedUploadThresholdBytes = 20L * 1024 * 1024;

    /// <summary>Gets or sets the logical store name registered with <c>IStorageStoreResolver</c> (defaults to <c>"box"</c>).</summary>
    public string StoreName { get; set; } = "box";

    /// <summary>Gets or sets the numeric Box target folder ID (defaults to <c>"0"</c>, the root folder).</summary>
    public string FolderId { get; set; } = "0";

    /// <summary>Gets or sets the async OAuth bearer access-token provider.</summary>
    public required Func<CancellationToken, ValueTask<string>> AccessTokenProvider { get; set; }

    /// <summary>Gets or sets the file-size threshold in bytes at or above which chunked upload sessions are used (defaults to 20 MiB).</summary>
    public long ChunkedUploadThresholdBytes { get; set; } = DefaultChunkedUploadThresholdBytes;
}

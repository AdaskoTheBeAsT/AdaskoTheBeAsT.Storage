using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.WebDav;

/// <summary>Configures a WebDAV (RFC 4918) storage target.</summary>
public sealed class WebDavStorageOptions
{
    /// <summary>Gets or sets the logical store name registered in DI (defaults to <c>webdav</c>).</summary>
    public string StoreName { get; init; } = "webdav";

    /// <summary>Gets or sets the absolute base URI of the WebDAV collection.</summary>
    /// <remarks>HTTPS is required unless <see cref="AllowInsecureHttp"/> is explicitly enabled.</remarks>
    public required Uri BaseUri { get; init; }

    /// <summary>Gets or sets an optional relative directory path inside <see cref="BaseUri"/>.</summary>
    public string Directory { get; init; } = string.Empty;

    /// <summary>Gets or sets an optional callback that authenticates each outbound WebDAV request.</summary>
    public Func<HttpRequestMessage, CancellationToken, ValueTask>? AuthenticateAsync { get; init; }

    /// <summary>
    /// Gets or sets whether missing <see cref="Directory"/> segments are created with <c>MKCOL</c> before writing.
    /// </summary>
    public bool EnsureDirectoryExists { get; init; }

    /// <summary>
    /// Gets or sets whether plaintext <c>http://</c> endpoints are allowed. Disabled by default to require HTTPS.
    /// </summary>
    public bool AllowInsecureHttp { get; init; }
}

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Artifactory;

/// <summary>Configures a JFrog Artifactory storage target (Generic or arbitrary binary repository).</summary>
public sealed class ArtifactoryStorageOptions
{
    /// <summary>Gets or sets the logical store name registered in DI (defaults to <c>artifactory</c>).</summary>
    public string StoreName { get; init; } = "artifactory";

    /// <summary>
    /// Gets or sets the absolute base URI of the Artifactory instance (for example, <c>https://company.jfrog.io/artifactory/</c>).
    /// </summary>
    /// <remarks>HTTPS is required unless <see cref="AllowInsecureHttp"/> is explicitly enabled.</remarks>
    public required Uri BaseUri { get; init; }

    /// <summary>Gets or sets the Artifactory repository key (for example, <c>uploads-generic-local</c>).</summary>
    public required string Repository { get; init; }

    /// <summary>Gets or sets an optional relative folder prefix inside <see cref="Repository"/>.</summary>
    public string Prefix { get; init; } = string.Empty;

    /// <summary>Gets or sets an optional callback that authenticates each outbound Artifactory request.</summary>
    public Func<HttpRequestMessage, CancellationToken, ValueTask>? AuthenticateAsync { get; init; }

    /// <summary>
    /// Gets or sets whether a streaming SHA-256 digest is calculated and sent in <c>X-Checksum-Sha256</c> so Artifactory
    /// verifies payload integrity on deploy. Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeSha256Checksum { get; init; } = true;

    /// <summary>
    /// Gets or sets whether <see cref="ArtifactoryStorage"/> issues a <c>HEAD</c> check before <c>PUT</c> when
    /// <c>Overwrite</c> is <see langword="false"/> to enforce create-only semantics. Defaults to <see langword="true"/>.
    /// </summary>
    public bool PreventOverwrite { get; init; } = true;

    /// <summary>
    /// Gets or sets whether the content type is attached as the <c>upload.mime-type</c> matrix property on deploy.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeMimeTypeProperty { get; init; } = true;

    /// <summary>Gets or sets optional JFrog Artifactory matrix properties attached to deployed artifacts.</summary>
    public IReadOnlyDictionary<string, string>? Properties { get; init; }

    /// <summary>
    /// Gets or sets whether plaintext <c>http://</c> endpoints are allowed. Disabled by default to require HTTPS.
    /// </summary>
    public bool AllowInsecureHttp { get; init; }
}

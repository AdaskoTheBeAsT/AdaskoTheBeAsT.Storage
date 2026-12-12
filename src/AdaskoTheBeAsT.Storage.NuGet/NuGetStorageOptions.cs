using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.NuGet;

/// <summary>Configures a NuGet v3 package feed storage target (BaGet, NuGet.Server, Artifactory, Azure Artifacts, GitHub Packages, etc.).</summary>
public sealed class NuGetStorageOptions
{
    /// <summary>Gets or sets the logical store name registered in DI (defaults to <c>nuget</c>).</summary>
    public string StoreName { get; init; } = "nuget";

    /// <summary>
    /// Gets or sets the NuGet v3 service index URI (for example, <c>https://feed.example.com/v3/index.json</c>).
    /// Used to discover <c>PackagePublish/2.0.0</c> and <c>PackageBaseAddress/3.0.0</c> when explicit URIs are omitted.
    /// </summary>
    public Uri? ServiceIndexUri { get; init; }

    /// <summary>Gets or sets an explicit <c>PackagePublish/2.0.0</c> push/delete endpoint URI, bypassing service-index discovery.</summary>
    public Uri? PublishEndpointUri { get; init; }

    /// <summary>Gets or sets an explicit <c>PackageBaseAddress/3.0.0</c> flat-container download base URI, bypassing service-index discovery.</summary>
    public Uri? PackageBaseAddressUri { get; init; }

    /// <summary>Gets or sets how written objects are stored as NuGet packages. Defaults to <see cref="NuGetPackageMode.NativeNupkg"/>.</summary>
    public NuGetPackageMode PackageMode { get; init; } = NuGetPackageMode.NativeNupkg;

    /// <summary>Gets or sets the package ID prefix used when <see cref="PackageMode"/> is <see cref="NuGetPackageMode.WrapContent"/>.</summary>
    public string PackageIdPrefix { get; init; } = "Storage.Object";

    /// <summary>Gets or sets the SemVer package version used when <see cref="PackageMode"/> is <see cref="NuGetPackageMode.WrapContent"/>.</summary>
    public string WrappedPackageVersion { get; init; } = "1.0.0";

    /// <summary>Gets or sets the package authors metadata used when <see cref="PackageMode"/> is <see cref="NuGetPackageMode.WrapContent"/>.</summary>
    public string WrappedPackageAuthors { get; init; } = "AdaskoTheBeAsT.Storage";

    /// <summary>
    /// Gets or sets whether reads in <see cref="NuGetPackageMode.WrapContent"/> mode extract and stream the original
    /// wrapped payload rather than the outer <c>.nupkg</c> archive. Defaults to <see langword="true"/>.
    /// </summary>
    public bool UnwrapWrappedContent { get; init; } = true;

    /// <summary>Gets or sets an optional callback that authenticates each outbound NuGet HTTP request.</summary>
    public Func<HttpRequestMessage, CancellationToken, ValueTask>? AuthenticateAsync { get; init; }

    /// <summary>Gets or sets whether plaintext <c>http://</c> endpoints are allowed. Disabled by default to require HTTPS.</summary>
    public bool AllowInsecureHttp { get; init; }
}

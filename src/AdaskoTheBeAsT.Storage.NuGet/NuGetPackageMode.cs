namespace AdaskoTheBeAsT.Storage.NuGet;

/// <summary>Controls how objects are packaged for storage in a NuGet v3 feed.</summary>
public enum NuGetPackageMode
{
    /// <summary>
    /// Expects written objects to be valid <c>.nupkg</c> archives. Package ID and version are read from the archive's
    /// <c>.nuspec</c> manifest, pushed verbatim, and read verbatim.
    /// </summary>
    NativeNupkg,

    /// <summary>
    /// Wraps any object into a deterministic <c>.nupkg</c> archive under
    /// <see cref="NuGetStorageOptions.PackageIdPrefix"/>.<c>{key}</c> with version
    /// <see cref="NuGetStorageOptions.WrappedPackageVersion"/>.
    /// </summary>
    WrapContent,
}

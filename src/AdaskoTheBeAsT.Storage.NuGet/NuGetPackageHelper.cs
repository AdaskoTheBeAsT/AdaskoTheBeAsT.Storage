using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.NuGet;

internal static class NuGetPackageHelper
{
    internal const string WrappedEntryPrefix = "content/";
    private const int MaxNuspecBytes = 512 * 1024;

    public static (string Id, string Version) ReadNuspecIdentity(
        Stream nupkgStream,
        string storeName,
        string objectKey)
    {
        ArgumentNullException.ThrowIfNull(nupkgStream);
        if (!nupkgStream.CanSeek)
        {
            throw new ArgumentException(
                "Reading a NuGet package manifest requires a seekable stream.",
                nameof(nupkgStream));
        }

        var origin = nupkgStream.Position;
        try
        {
            using var archive = new ZipArchive(nupkgStream, ZipArchiveMode.Read, leaveOpen: true);
            var nuspecEntry = FindRootNuspecEntry(archive, storeName, objectKey);
            return ParseNuspecXml(nuspecEntry, storeName, objectKey);
        }
        catch (InvalidDataException ex)
        {
            throw new StorageException(
                StorageError.InvalidRequest,
                "Uploaded object is not a valid .nupkg archive.",
                storeName: storeName,
                objectKey: objectKey,
                innerException: ex);
        }
        finally
        {
            nupkgStream.Position = origin;
        }
    }

    public static async Task<FileStream> CreateWrappedPackageAsync(
        StorageWriteRequest request,
        string normalizedKey,
        Stream source,
        string packageId,
        string version,
        string authors,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"storage-nupkg-{Guid.NewGuid():N}.nupkg");
#pragma warning disable SCS0018, SEC0112 // Path is generated from Path.GetTempPath() and a random GUID.
        var tempStream = new FileStream(
            tempPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: StorageStreamHelper.DefaultBufferSize,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
#pragma warning restore SCS0018, SEC0112

        try
        {
            var archive = new ZipArchive(tempStream, ZipArchiveMode.Create, leaveOpen: true);
            await using (archive.ConfigureAwait(false))
            {
                await WriteNuspecEntryAsync(archive, request, packageId, version, authors, cancellationToken)
                    .ConfigureAwait(false);
                var payloadEntry = archive.CreateEntry(
                    $"{WrappedEntryPrefix}{normalizedKey}",
                    CompressionLevel.NoCompression);
                var payloadStream = await payloadEntry.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using (payloadStream.ConfigureAwait(false))
                {
                    await source.CopyToAsync(payloadStream, StorageStreamHelper.DefaultBufferSize, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            tempStream.Position = 0;
            return tempStream;
        }
        catch
        {
            await tempStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static string BuildWrappedPackageId(
        string prefix,
        string normalizedKey,
        string storeName)
    {
        var sanitizedKey = normalizedKey.Replace('/', '.');
        var packageId = $"{prefix}.{sanitizedKey}";
        try
        {
            ValidatePackageId(packageId, nameof(normalizedKey));
        }
        catch (ArgumentException ex)
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                ex.Message,
                storeName: storeName,
                objectKey: normalizedKey,
                innerException: ex);
        }

        return packageId;
    }

    public static (string Id, string Version) ParseReceiptId(
        string receiptId,
        string storeName)
    {
        if (string.IsNullOrWhiteSpace(receiptId))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Expected NuGet object key in the format '{packageId}/{version}'.",
                storeName: storeName,
                objectKey: receiptId ?? string.Empty);
        }

        var parts = receiptId.Trim().Split('/');
        if (parts.Length != 2)
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Expected NuGet object key in the format '{packageId}/{version}'.",
                storeName: storeName,
                objectKey: receiptId);
        }

        try
        {
            ValidatePackageId(parts[0], nameof(receiptId));
            ValidatePackageVersion(parts[1], nameof(receiptId));
        }
        catch (ArgumentException ex)
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                ex.Message,
                storeName: storeName,
                objectKey: receiptId,
                innerException: ex);
        }

        return (parts[0], parts[1]);
    }

    public static void ValidatePackageId(
        string? id,
        string paramName)
    {
        if (string.IsNullOrWhiteSpace(id)
            || id.Length > 128
            || id.Contains("..", StringComparison.Ordinal)
#pragma warning disable MA0001 // StartsWith/EndsWith(char) are ordinal and net10.0 has no (char, StringComparison) overloads.
            || id.StartsWith('.')
            || id.EndsWith('.'))
#pragma warning restore MA0001
        {
            throw new ArgumentException($"Invalid NuGet package ID '{id}'.", paramName);
        }

        foreach (var ch in id)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
            {
                throw new ArgumentException($"Invalid character '{ch}' in NuGet package ID '{id}'.", paramName);
            }
        }
    }

    public static void ValidatePackageVersion(
        string? version,
        string paramName)
    {
        if (string.IsNullOrWhiteSpace(version)
            || version.Length > 64
            || version.Contains("..", StringComparison.Ordinal)
#pragma warning disable MA0001 // StartsWith/EndsWith(char) are ordinal and net10.0 has no (char, StringComparison) overloads.
            || version.StartsWith('.')
            || version.EndsWith('.'))
#pragma warning restore MA0001
        {
            throw new ArgumentException($"Invalid NuGet package version '{version}'.", paramName);
        }

        foreach (var ch in version)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '+'))
            {
                throw new ArgumentException(
                    $"Invalid character '{ch}' in NuGet package version '{version}'.",
                    paramName);
            }
        }
    }

    public static Uri BuildFlatContainerPackageUri(
        Uri packageBaseAddress,
        string id,
        string version)
    {
        var lowerId = id.ToLowerInvariant();
        var lowerVersion = version.ToLowerInvariant();
        return new Uri(
            packageBaseAddress,
            $"{Uri.EscapeDataString(lowerId)}/{Uri.EscapeDataString(lowerVersion)}/{Uri.EscapeDataString(lowerId)}.{Uri.EscapeDataString(lowerVersion)}.nupkg");
    }

    public static Uri BuildDeletePackageUri(
        Uri publishEndpoint,
        string id,
        string version)
    {
#pragma warning disable MA0001 // EndsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        var baseStr = publishEndpoint.AbsoluteUri.EndsWith('/')
#pragma warning restore MA0001
            ? publishEndpoint.AbsoluteUri
            : publishEndpoint.AbsoluteUri + "/";
        var lowerId = id.ToLowerInvariant();
        var lowerVersion = version.ToLowerInvariant();
        return new Uri(
            new Uri(baseStr, UriKind.Absolute),
            $"{Uri.EscapeDataString(lowerId)}/{Uri.EscapeDataString(lowerVersion)}");
    }

    private static ZipArchiveEntry FindRootNuspecEntry(
        ZipArchive archive,
        string storeName,
        string objectKey)
    {
        ZipArchiveEntry? nuspecEntry = null;
        foreach (var entry in archive.Entries.Where(static e =>
                     !e.FullName.Contains('/', StringComparison.Ordinal)
                     && !e.FullName.Contains('\\', StringComparison.Ordinal)
                     && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)))
        {
            if (nuspecEntry is not null)
            {
                throw new StorageException(
                    StorageError.InvalidRequest,
                    "NuGet package contains multiple root .nuspec manifests.",
                    storeName: storeName,
                    objectKey: objectKey);
            }

            nuspecEntry = entry;
        }

        if (nuspecEntry is null)
        {
            throw new StorageException(
                StorageError.InvalidRequest,
                "Uploaded object is not a valid .nupkg archive: root .nuspec manifest not found.",
                storeName: storeName,
                objectKey: objectKey);
        }

        if (nuspecEntry.Length <= 0
            || nuspecEntry.Length > MaxNuspecBytes)
        {
            throw new StorageException(
                StorageError.InvalidRequest,
                "The .nuspec manifest is empty or exceeds the maximum supported size.",
                storeName: storeName,
                objectKey: objectKey);
        }

        return nuspecEntry;
    }

    private static (string Id, string Version) ParseNuspecXml(
        ZipArchiveEntry nuspecEntry,
        string storeName,
        string objectKey)
    {
        using var entryStream = nuspecEntry.Open();
        var xmlSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxNuspecBytes,
        };

        using var xmlReader = XmlReader.Create(entryStream, xmlSettings);
        var doc = XDocument.Load(xmlReader);
        var metadata = doc.Root?.Elements()
                           .FirstOrDefault(static e => string.Equals(
                               e.Name.LocalName,
                               "metadata",
                               StringComparison.Ordinal))
                       ?? throw new StorageException(
                           StorageError.InvalidRequest,
                           "The .nuspec manifest is missing a <metadata> element.",
                           storeName: storeName,
                           objectKey: objectKey);

        var id = metadata.Elements()
            .FirstOrDefault(static e => string.Equals(e.Name.LocalName, "id", StringComparison.Ordinal))
            ?.Value.Trim();
        var version = metadata.Elements()
            .FirstOrDefault(static e => string.Equals(e.Name.LocalName, "version", StringComparison.Ordinal))
            ?.Value.Trim();

        ValidatePackageId(id, nameof(nuspecEntry));
        ValidatePackageVersion(version, nameof(nuspecEntry));
        return (id!, version!);
    }

    private static async Task WriteNuspecEntryAsync(
        ZipArchive archive,
        StorageWriteRequest request,
        string packageId,
        string version,
        string authors,
        CancellationToken cancellationToken)
    {
        const string ns = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd";
        var nuspecEntry = archive.CreateEntry($"{packageId}.nuspec", CompressionLevel.Fastest);
        var nuspecStream = await nuspecEntry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (nuspecStream.ConfigureAwait(false))
        {
            var description = string.Create(
                CultureInfo.InvariantCulture,
                $"Storage payload ({request.ContentType}, {request.Length} bytes)");
            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", standalone: null),
                new XElement(
                    XName.Get("package", ns),
                    new XElement(
                        XName.Get("metadata", ns),
                        new XElement(XName.Get("id", ns), packageId),
                        new XElement(XName.Get(nameof(version), ns), version),
                        new XElement(XName.Get(nameof(authors), ns), authors),
                        new XElement(XName.Get(nameof(description), ns), description))));

            var xmlBytes = Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
            await nuspecStream.WriteAsync(xmlBytes, cancellationToken).ConfigureAwait(false);
        }
    }
}

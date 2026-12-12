using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.NuGet;

/// <summary>
/// Reads and writes <c>.nupkg</c> packages (or wrapped binary payloads) against a NuGet v3 feed using
/// <c>PackagePublish/2.0.0</c> and <c>PackageBaseAddress/3.0.0</c>.
/// </summary>
/// <remarks>Use a trusted <see cref="HttpClient"/> with automatic redirects and cookies disabled.</remarks>
public sealed class NuGetStorage
    : IReadStorage,
        IWriteStorage,
        IDisposable
{
    private readonly HttpClient _client;
    private readonly NuGetEndpointResolver _endpoints;
    private readonly NuGetPackageMode _packageMode;
    private readonly string _packageIdPrefix;
    private readonly string _wrappedPackageVersion;
    private readonly string _wrappedPackageAuthors;
    private readonly bool _unwrapWrappedContent;
    private readonly Func<HttpRequestMessage, CancellationToken, ValueTask>? _authenticateAsync;

    public NuGetStorage(
        HttpClient client,
        NuGetStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        if (!Enum.IsDefined(options.PackageMode))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unsupported NuGet package mode.");
        }

        if (options.PackageMode == NuGetPackageMode.WrapContent)
        {
            NuGetPackageHelper.ValidatePackageId(options.PackageIdPrefix, nameof(options));
            NuGetPackageHelper.ValidatePackageVersion(options.WrappedPackageVersion, nameof(options));
            ArgumentException.ThrowIfNullOrWhiteSpace(options.WrappedPackageAuthors);
        }

        StoreName = options.StoreName.Trim();
        _client = client;
        _endpoints = new NuGetEndpointResolver(client, options);
        _packageMode = options.PackageMode;
        _packageIdPrefix = options.PackageIdPrefix;
        _wrappedPackageVersion = options.WrappedPackageVersion;
        _wrappedPackageAuthors = options.WrappedPackageAuthors;
        _unwrapWrappedContent = options.UnwrapWrappedContent;
        _authenticateAsync = options.AuthenticateAsync;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(NuGet);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var (id, version) = NuGetPackageHelper.ParseReceiptId(objectKey, StoreName);
        var normalizedKey = $"{id}/{version}";
        try
        {
            var packageBaseAddress =
                await _endpoints.GetPackageBaseAddressAsync(cancellationToken).ConfigureAwait(false);
            var packageUri = NuGetPackageHelper.BuildFlatContainerPackageUri(packageBaseAddress, id, version);

            using var request = new HttpRequestMessage(HttpMethod.Head, packageUri);
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            EnsureHttpSuccess(response, normalizedKey);

            return new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: response.Content.Headers.ContentLength,
                ContentType: response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                Version: response.Headers.ETag?.ToString() ?? version,
                LastModified: response.Content.Headers.LastModified);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpRequestException(ex, normalizedKey);
        }
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var (id, version) = NuGetPackageHelper.ParseReceiptId(request.ObjectKey, StoreName);
        var normalizedKey = $"{id}/{version}";
        try
        {
            var packageBaseAddress =
                await _endpoints.GetPackageBaseAddressAsync(cancellationToken).ConfigureAwait(false);
            var packageUri = NuGetPackageHelper.BuildFlatContainerPackageUri(packageBaseAddress, id, version);

            if (_packageMode == NuGetPackageMode.WrapContent && _unwrapWrappedContent)
            {
                return await OpenWrappedContentAsync(packageUri, normalizedKey, version, request, cancellationToken)
                    .ConfigureAwait(false);
            }

            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, packageUri);
            StorageRangeHelper.ApplyRangeAndIfMatch(httpRequest, request);
#pragma warning disable IDISP001 // Ownership transfers to StorageRangeHelper.FromHttpResponseAsync.
            var response = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
            var versionOverride = response.Headers.ETag is null ? version : null;
            return await StorageRangeHelper.FromHttpResponseAsync(
                    response,
                    request.Range,
                    supportsRange: true,
                    StoreName,
                    normalizedKey,
                    cancellationToken,
                    versionOverride: versionOverride)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpRequestException(ex, normalizedKey);
        }
    }

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        CancellationToken cancellationToken = default) =>
        WriteCoreAsync(request, source, progress: null, cancellationToken);

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long> progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return WriteCoreAsync(request, source, progress, cancellationToken);
    }

    public async Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var (id, version) = NuGetPackageHelper.ParseReceiptId(receipt.Id, StoreName);
        var normalizedKey = $"{id}/{version}";
        try
        {
            var publishUri = await _endpoints.GetPublishEndpointAsync(cancellationToken).ConfigureAwait(false);
            var deleteUri = NuGetPackageHelper.BuildDeletePackageUri(publishUri, id, version);

            using var request = new HttpRequestMessage(HttpMethod.Delete, deleteUri);
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            EnsureHttpSuccess(response, normalizedKey);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpRequestException(ex, normalizedKey);
        }
    }

    public void Dispose() => _endpoints.Dispose();

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken token)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);

        FileStream? tempWrapped = null;
        try
        {
            var publishUri = await _endpoints.GetPublishEndpointAsync(token).ConfigureAwait(false);
            var (packageId, packageVersion, uploadStream, uploadLength, createdTemp) =
                await PreparePackageAsync(request, key, source, token).ConfigureAwait(false);
            tempWrapped = createdTemp;

            using var multipart = new MultipartFormDataContent();
            using var partContent = new ProgressStreamContent(uploadStream, uploadLength, request.Length, progress);
            multipart.Add(partContent, "package", $"{packageId}.{packageVersion}.nupkg");

            using var httpRequest = new HttpRequestMessage(HttpMethod.Put, publishUri)
            {
                Content = multipart,
            };

            using var response = await SendAsync(httpRequest, token).ConfigureAwait(false);
            EnsureHttpSuccess(response, $"{packageId}/{packageVersion}");

            var receiptVersion = response.Headers.ETag?.Tag ?? packageVersion;
            return new StorageWriteReceipt($"{packageId}/{packageVersion}", receiptVersion);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpRequestException(ex, key);
        }
        finally
        {
            if (tempWrapped is not null)
            {
                await tempWrapped.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<(string Id, string Version, Stream Stream, long Length, FileStream? Temp)> PreparePackageAsync(
        StorageWriteRequest request,
        string normalizedKey,
        Stream source,
        CancellationToken token)
    {
        if (_packageMode == NuGetPackageMode.WrapContent)
        {
            var packageId = NuGetPackageHelper.BuildWrappedPackageId(_packageIdPrefix, normalizedKey, StoreName);
            var packageVersion = _wrappedPackageVersion;
            var tempWrapped = await NuGetPackageHelper.CreateWrappedPackageAsync(
                    request,
                    normalizedKey,
                    source,
                    packageId,
                    packageVersion,
                    _wrappedPackageAuthors,
                    token)
                .ConfigureAwait(false);
            return (packageId, packageVersion, tempWrapped, tempWrapped.Length, tempWrapped);
        }

        var (nativeId, nativeVersion) = NuGetPackageHelper.ReadNuspecIdentity(source, StoreName, normalizedKey);
        return (nativeId, nativeVersion, source, request.Length, null);
    }

    private async Task<StorageReadResult> OpenWrappedContentAsync(
        Uri packageUri,
        string normalizedKey,
        string packageVersion,
        StorageReadRequest request,
        CancellationToken cancellationToken)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, packageUri);
        if (!string.IsNullOrWhiteSpace(request.IfMatch))
        {
            httpRequest.Headers.TryAddWithoutValidation("If-Match", request.IfMatch);
        }

        using var response = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        EnsureHttpSuccess(response, normalizedKey);

        var etag = response.Headers.ETag?.ToString() ?? packageVersion;
        var lastModified = response.Content.Headers.LastModified;

        var tempPayloadPath = Path.Combine(Path.GetTempPath(), $"storage-nupkg-payload-{Guid.NewGuid():N}.bin");
#pragma warning disable CA2000, IDISP001, SCS0018, SEC0112 // Ownership transfers to StorageReadResult; temp path uses GUID.
        var payloadStream = new FileStream(
            tempPayloadPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: StorageStreamHelper.DefaultBufferSize,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
#pragma warning restore CA2000, IDISP001, SCS0018, SEC0112

        try
        {
            await ExtractWrappedEntryAsync(response, payloadStream, normalizedKey, cancellationToken)
                .ConfigureAwait(false);
            return CreateWrappedReadResult(payloadStream, normalizedKey, etag, lastModified, request);
        }
        catch
        {
            await payloadStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ExtractWrappedEntryAsync(
        HttpResponseMessage response,
        FileStream payloadStream,
        string normalizedKey,
        CancellationToken cancellationToken)
    {
        var tempNupkgPath = Path.Combine(Path.GetTempPath(), $"storage-nupkg-dl-{Guid.NewGuid():N}.nupkg");
#pragma warning disable SCS0018, SEC0112 // Temp path uses Path.GetTempPath() and a random GUID.
        var nupkgStream = new FileStream(
            tempNupkgPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: StorageStreamHelper.DefaultBufferSize,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
#pragma warning restore SCS0018, SEC0112
        await using (nupkgStream.ConfigureAwait(false))
        {
            var remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (remote.ConfigureAwait(false))
            {
                await remote.CopyToAsync(nupkgStream, StorageStreamHelper.DefaultBufferSize, cancellationToken)
                    .ConfigureAwait(false);
            }

            nupkgStream.Position = 0;
#pragma warning disable CC0022 // Disposed via await using on the next line.
            var archive = new ZipArchive(nupkgStream, ZipArchiveMode.Read, leaveOpen: true);
#pragma warning restore CC0022
            await using (archive.ConfigureAwait(false))
            {
                var contentEntry = archive.Entries.FirstOrDefault(static e =>
                                       e.FullName.StartsWith(
                                           NuGetPackageHelper.WrappedEntryPrefix,
                                           StringComparison.Ordinal)
                                       && e.FullName.Length > NuGetPackageHelper.WrappedEntryPrefix.Length)
                                   ?? throw new StorageException(
                                       StorageError.NotFound,
                                       "The NuGet package did not contain a wrapped payload entry.",
                                       storeName: StoreName,
                                       objectKey: normalizedKey);

                var entryStream = await contentEntry.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using (entryStream.ConfigureAwait(false))
                {
                    await entryStream.CopyToAsync(
                            payloadStream,
                            StorageStreamHelper.DefaultBufferSize,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    private StorageReadResult CreateWrappedReadResult(
        FileStream payloadStream,
        string normalizedKey,
        string etag,
        DateTimeOffset? lastModified,
        StorageReadRequest request)
    {
        var totalLength = payloadStream.Length;
        var metadata = new StorageObjectMetadata(
            StoreName,
            normalizedKey,
            Length: totalLength,
            Version: etag,
            LastModified: lastModified);

        if (request.Range is { } range)
        {
            var contentRange = StorageRangeHelper.ResolveRange(totalLength, range, StoreName, normalizedKey);
            payloadStream.Position = contentRange.From;
#pragma warning disable IDISP001 // Ownership transfers to StorageReadResult.
            Stream bounded = new BoundedReadStream(payloadStream, contentRange.Length, leaveOpen: false);
#pragma warning restore IDISP001
            return new StorageReadResult(
                bounded,
                length: contentRange.Length,
                version: etag,
                lastModified: lastModified,
                contentRange: contentRange,
                supportsRange: true,
                metadata: metadata);
        }

        payloadStream.Position = 0;
        return new StorageReadResult(
            payloadStream,
            length: totalLength,
            version: etag,
            lastModified: lastModified,
            supportsRange: true,
            metadata: metadata);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken token)
    {
        if (_authenticateAsync is not null)
        {
            await _authenticateAsync(request, token).ConfigureAwait(false);
        }

        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    private void EnsureHttpSuccess(
        HttpResponseMessage response,
        string key)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var error = response.StatusCode switch
        {
            HttpStatusCode.NotFound => StorageError.NotFound,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StorageError.Unauthorized,
            HttpStatusCode.Conflict => StorageError.AlreadyExists,
            HttpStatusCode.PreconditionFailed => StorageError.PreconditionFailed,
            HttpStatusCode.RequestedRangeNotSatisfiable => StorageError.RangeNotSatisfiable,
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
                StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        throw new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"NuGet request failed with HTTP {(int)response.StatusCode} ({response.StatusCode})."),
            storeName: StoreName,
            objectKey: key);
    }

    private StorageException MapHttpRequestException(
        HttpRequestException ex,
        string key) =>
        new(
            StorageError.Unavailable,
            ex.Message,
            storeName: StoreName,
            objectKey: key,
            innerException: ex);

    private sealed class ProgressStreamContent : HttpContent
    {
#pragma warning disable CA2213 // Borrowed stream owned by the caller.
        private readonly Stream _source;
#pragma warning restore CA2213
        private readonly long _streamLength;
        private readonly long _reportedTotalBytes;
        private readonly IProgress<long>? _progress;

        public ProgressStreamContent(
            Stream source,
            long streamLength,
            long reportedTotalBytes,
            IProgress<long>? progress)
        {
            _source = source;
            _streamLength = streamLength;
            _reportedTotalBytes = reportedTotalBytes;
            _progress = progress;
            Headers.ContentLength = streamLength;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(StorageStreamHelper.DefaultBufferSize);
            try
            {
                long written = 0;
                while (written < _streamLength)
                {
                    var count = (int)Math.Min(buffer.Length, _streamLength - written);
                    await _source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    written += count;
                    if (_progress is not null)
                    {
                        var scaled = _streamLength == _reportedTotalBytes
                            ? written
                            : Math.Clamp(
                                (long)((Int128)written * _reportedTotalBytes / _streamLength),
                                0,
                                _reportedTotalBytes);
                        _progress.Report(scaled);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _streamLength;
            return true;
        }
    }
}

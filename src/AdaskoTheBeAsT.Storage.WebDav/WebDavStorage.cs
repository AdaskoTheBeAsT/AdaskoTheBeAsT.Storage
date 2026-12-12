using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.WebDav;

/// <summary>
/// Streams objects to and from a WebDAV (RFC 4918) collection using a temporary <c>.partial</c> resource and an atomic
/// <c>MOVE</c> on writes, and HTTP Range/ETag semantics on reads.
/// </summary>
/// <remarks>Use a trusted <see cref="HttpClient"/> with automatic redirects and cookies disabled.</remarks>
public sealed class WebDavStorage
    : IReadStorage,
        IWriteStorage
{
    private static readonly HttpMethod MoveMethod = new("MOVE");
    private static readonly HttpMethod MkcolMethod = new("MKCOL");

    private readonly HttpClient _client;
    private readonly Uri _baseUri;
    private readonly string[] _directorySegments;
    private readonly Uri _collectionUri;
    private readonly Func<HttpRequestMessage, CancellationToken, ValueTask>? _authenticateAsync;
    private readonly bool _ensureDirectoryExists;

    public WebDavStorage(
        HttpClient client,
        WebDavStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        StoreName = options.StoreName.Trim();
        _client = client;
        _baseUri = NormalizeBaseUri(options.BaseUri, options.AllowInsecureHttp);
        _directorySegments = ParseDirectorySegments(options.Directory);
        _collectionUri = BuildCollectionUri(_baseUri, _directorySegments);
        _authenticateAsync = options.AuthenticateAsync;
        _ensureDirectoryExists = options.EnsureDirectoryExists;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(WebDav);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var resourceUri = BuildResourceUri(_collectionUri, normalizedKey);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, resourceUri);
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            EnsureHttpSuccess(response, normalizedKey, isMoveConflict: false);

            return new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: response.Content.Headers.ContentLength,
                ContentType: response.Content.Headers.ContentType?.MediaType,
                Version: response.Headers.ETag?.ToString(),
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

        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var resourceUri = BuildResourceUri(_collectionUri, normalizedKey);
        try
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, resourceUri);
            StorageRangeHelper.ApplyRangeAndIfMatch(httpRequest, request);
#pragma warning disable IDISP001 // Ownership transfers to StorageRangeHelper.FromHttpResponseAsync.
            var response = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
            return await StorageRangeHelper.FromHttpResponseAsync(
                    response,
                    request.Range,
                    supportsRange: true,
                    StoreName,
                    normalizedKey,
                    cancellationToken)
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
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, receipt.Id);
        var finalUri = BuildResourceUri(_collectionUri, normalizedKey);
        try
        {
            await DeleteResourceAsync(finalUri, receipt.Version, normalizedKey, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpRequestException(ex, normalizedKey);
        }
    }

    internal static Uri NormalizeBaseUri(
        Uri baseUri,
        bool allowInsecureHttp)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri
            || baseUri.UserInfo.Length != 0
            || baseUri.Query.Length != 0
            || baseUri.Fragment.Length != 0)
        {
            throw new ArgumentException(
                "Expected an absolute WebDAV base URI without embedded credentials, query, or fragment.",
                nameof(baseUri));
        }

        var isHttps = string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps
            && !(allowInsecureHttp && isHttp))
        {
            throw new ArgumentException(
                "WebDAV base URI must use HTTPS unless AllowInsecureHttp is explicitly enabled.",
                nameof(baseUri));
        }

        var normalized = baseUri.AbsoluteUri;
#pragma warning disable MA0001 // EndsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        return normalized.EndsWith('/') ? baseUri : new Uri($"{normalized}/", UriKind.Absolute);
#pragma warning restore MA0001
    }

    internal static string[] ParseDirectorySegments(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (directory.Length == 0)
        {
            return [];
        }

        if (directory.Contains('\0', StringComparison.Ordinal)
            || directory.Contains('\\', StringComparison.Ordinal))
        {
            throw new ArgumentException("Configure a valid WebDAV relative directory path.", nameof(directory));
        }

        var segments = directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(static segment => segment is "." or ".."))
        {
            throw new ArgumentException(
                "WebDAV directory path cannot contain relative navigation segments.",
                nameof(directory));
        }

        return segments;
    }

    internal static Uri BuildCollectionUri(
        Uri baseUri,
        string[] directorySegments)
    {
        var current = baseUri;
        foreach (var segment in directorySegments)
        {
            current = new Uri(current, $"{Uri.EscapeDataString(segment)}/");
        }

        return current;
    }

    internal static Uri BuildResourceUri(
        Uri collectionUri,
        string normalizedKey)
    {
        var escaped = string.Join('/', normalizedKey.Split('/').Select(Uri.EscapeDataString));
        return new Uri(collectionUri, escaped);
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken token)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);

        if (_ensureDirectoryExists)
        {
            await EnsureDirectoriesAsync(key, token).ConfigureAwait(false);
        }

        var finalUri = BuildResourceUri(_collectionUri, key);
        var partialUri = BuildResourceUri(_collectionUri, $"{key}.{Guid.NewGuid():N}.partial");

        try
        {
            await PutPartialAsync(partialUri, source, request, progress, key, token).ConfigureAwait(false);
            var etag = await MovePartialAsync(partialUri, finalUri, request.Overwrite, key, token)
                .ConfigureAwait(false);
            return new StorageWriteReceipt(key, etag);
        }
        catch (Exception error)
        {
            var mapped = error is HttpRequestException hre ? MapHttpRequestException(hre, key) : error;
            await StorageStreamHelper.CleanupAsync(
                    ct => DeleteResourceAsync(partialUri, ifMatch: null, key, ct),
                    mapped)
                .ConfigureAwait(false);
            if (ReferenceEquals(mapped, error))
            {
                throw;
            }

            throw mapped;
        }
    }

    private async Task PutPartialAsync(
        Uri partialUri,
        Stream source,
        StorageWriteRequest request,
        IProgress<long>? progress,
        string key,
        CancellationToken token)
    {
        using var putRequest = new HttpRequestMessage(HttpMethod.Put, partialUri)
        {
            Content = new ProgressStreamContent(source, request.Length, request.ContentType, progress),
        };
        using var putResponse = await SendAsync(putRequest, token).ConfigureAwait(false);
        EnsureHttpSuccess(putResponse, key, isMoveConflict: false);
    }

    private async Task<string?> MovePartialAsync(
        Uri partialUri,
        Uri finalUri,
        bool overwrite,
        string key,
        CancellationToken token)
    {
        using var moveRequest = new HttpRequestMessage(MoveMethod, partialUri);
        moveRequest.Headers.TryAddWithoutValidation("Destination", finalUri.AbsoluteUri);
        moveRequest.Headers.TryAddWithoutValidation("Overwrite", overwrite ? "T" : "F");
        using var moveResponse = await SendAsync(moveRequest, token).ConfigureAwait(false);
        EnsureHttpSuccess(moveResponse, key, isMoveConflict: !overwrite);
        return moveResponse.Headers.ETag?.Tag;
    }

    private async Task EnsureDirectoriesAsync(
        string normalizedKey,
        CancellationToken token)
    {
        var keySegments = normalizedKey.Split('/');
        var current = _baseUri;
        foreach (var segment in _directorySegments)
        {
            current = new Uri(current, $"{Uri.EscapeDataString(segment)}/");
            await CreateCollectionAsync(current, normalizedKey, token).ConfigureAwait(false);
        }

        for (var i = 0; i < keySegments.Length - 1; i++)
        {
            current = new Uri(current, $"{Uri.EscapeDataString(keySegments[i])}/");
            await CreateCollectionAsync(current, normalizedKey, token).ConfigureAwait(false);
        }
    }

    private async Task CreateCollectionAsync(
        Uri collectionUri,
        string key,
        CancellationToken token)
    {
        using var mkcol = new HttpRequestMessage(MkcolMethod, collectionUri);
        using var response = await SendAsync(mkcol, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Created
            or HttpStatusCode.OK
            or HttpStatusCode.NoContent
            or HttpStatusCode.MethodNotAllowed)
        {
            return;
        }

        EnsureHttpSuccess(response, key, isMoveConflict: false);
    }

    private async Task DeleteResourceAsync(
        Uri resourceUri,
        string? ifMatch,
        string key,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, resourceUri);
        if (!string.IsNullOrWhiteSpace(ifMatch))
        {
            request.Headers.IfMatch.ParseAdd(ifMatch);
        }

        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        EnsureHttpSuccess(response, key, isMoveConflict: false);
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
        string key,
        bool isMoveConflict)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var error = response.StatusCode switch
        {
            HttpStatusCode.NotFound => StorageError.NotFound,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StorageError.Unauthorized,
            HttpStatusCode.PreconditionFailed when isMoveConflict => StorageError.AlreadyExists,
            HttpStatusCode.PreconditionFailed => StorageError.PreconditionFailed,
            HttpStatusCode.Conflict => StorageError.AlreadyExists,
            HttpStatusCode.RequestedRangeNotSatisfiable => StorageError.RangeNotSatisfiable,
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
                StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        throw new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"WebDAV request failed with HTTP {(int)response.StatusCode} ({response.StatusCode})."),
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
        private readonly long _length;
        private readonly IProgress<long>? _progress;

        public ProgressStreamContent(
            Stream source,
            long length,
            string contentType,
            IProgress<long>? progress)
        {
            _source = source;
            _length = length;
            _progress = progress;
            Headers.ContentLength = length;
            Headers.ContentType = new MediaTypeHeaderValue(contentType);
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
                while (written < _length)
                {
                    var count = (int)Math.Min(buffer.Length, _length - written);
                    await _source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    written += count;
                    _progress?.Report(written);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}

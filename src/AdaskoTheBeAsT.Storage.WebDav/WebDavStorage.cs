using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.WebDav;

/// <summary>
/// Streams objects to and from a WebDAV (RFC 4918) collection using a temporary <c>.partial</c> resource and an atomic
/// <c>MOVE</c> on writes, and HTTP Range/ETag semantics on reads.
/// </summary>
/// <remarks>Use a trusted <see cref="HttpClient"/> with automatic redirects and cookies disabled.</remarks>
public sealed class WebDavStorage : ReadWriteStorageBase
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

    public override string StoreName { get; }

    public override string ProviderName => nameof(WebDav);

    public override async Task<StorageObjectMetadata> GetMetadataAsync(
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

    public override async Task<StorageReadResult> OpenReadAsync(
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

    public override async Task DeleteAsync(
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
        bool allowInsecureHttp) =>
        HttpStorageHelper.NormalizeBaseUri(baseUri, allowInsecureHttp, "WebDAV base", nameof(baseUri));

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
        string normalizedKey) =>
        HttpStorageHelper.BuildRelativeObjectUri(collectionUri, normalizedKey);

    protected override async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);

        if (_ensureDirectoryExists)
        {
            await EnsureDirectoriesAsync(key, cancellationToken).ConfigureAwait(false);
        }

        var finalUri = BuildResourceUri(_collectionUri, key);
        var partialUri = BuildResourceUri(_collectionUri, $"{key}.{Guid.NewGuid():N}.partial");

        try
        {
            await PutPartialAsync(partialUri, source, request, progress, key, cancellationToken).ConfigureAwait(false);
            var etag = await MovePartialAsync(partialUri, finalUri, request.Overwrite, key, cancellationToken)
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

    private Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken token) =>
        HttpStorageHelper.SendAuthenticatedAsync(_client, request, _authenticateAsync, token);

    private void EnsureHttpSuccess(
        HttpResponseMessage response,
        string key,
        bool isMoveConflict) =>
        HttpStorageHelper.EnsureHttpSuccess(response, "WebDAV", StoreName, key, isMoveConflict);

    private StorageException MapHttpRequestException(
        HttpRequestException ex,
        string key) =>
        HttpStorageHelper.MapHttpRequestException(ex, StoreName, key);
}

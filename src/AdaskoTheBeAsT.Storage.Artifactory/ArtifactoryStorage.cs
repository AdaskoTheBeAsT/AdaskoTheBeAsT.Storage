using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.Artifactory;

/// <summary>
/// Streams objects to and from a JFrog Artifactory repository using the Deploy Artifact REST API (<c>PUT</c>),
/// with optional SHA-256 integrity verification, create-only overwrite protection, matrix properties, and HTTP Range/ETag reads.
/// </summary>
/// <remarks>Use a trusted <see cref="HttpClient"/> with automatic redirects and cookies disabled.</remarks>
public sealed class ArtifactoryStorage
    : IReadStorage,
        IWriteStorage
{
    private const string Sha256ChecksumHeaderName = "X-Checksum-Sha256";

    private readonly HttpClient _client;
    private readonly Uri _collectionUri;
    private readonly Func<HttpRequestMessage, CancellationToken, ValueTask>? _authenticateAsync;
    private readonly bool _includeSha256Checksum;
    private readonly bool _preventOverwrite;
    private readonly bool _includeMimeTypeProperty;
    private readonly KeyValuePair<string, string>[] _properties;

    public ArtifactoryStorage(
        HttpClient client,
        ArtifactoryStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        StoreName = options.StoreName.Trim();
        _client = client;
        var baseUri = NormalizeBaseUri(options.BaseUri, options.AllowInsecureHttp);
        var repository = ValidateRepository(options.Repository);
        var prefixSegments = ParsePrefixSegments(options.Prefix);
        _collectionUri = BuildCollectionUri(baseUri, repository, prefixSegments);
        _authenticateAsync = options.AuthenticateAsync;
        _includeSha256Checksum = options.IncludeSha256Checksum;
        _preventOverwrite = options.PreventOverwrite;
        _includeMimeTypeProperty = options.IncludeMimeTypeProperty;
        _properties = ValidateProperties(options.Properties);
    }

    public string StoreName { get; }

    public string ProviderName => nameof(Artifactory);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        var artifactUri = BuildArtifactUri(_collectionUri, normalizedKey);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, artifactUri);
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            EnsureHttpSuccess(response, normalizedKey);

            var sha256 = TryGetHeader(response, Sha256ChecksumHeaderName);
            var version = response.Headers.ETag?.ToString()
                          ?? sha256
                          ?? TryGetHeader(response, "X-Checksum-Sha1");
            return new StorageObjectMetadata(
                StoreName,
                normalizedKey,
                Length: response.Content.Headers.ContentLength,
                ContentType: response.Content.Headers.ContentType?.MediaType,
                Version: version,
                LastModified: response.Content.Headers.LastModified,
                Sha256: sha256);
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
        var artifactUri = BuildArtifactUri(_collectionUri, normalizedKey);
        try
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, artifactUri);
            StorageRangeHelper.ApplyRangeAndIfMatch(httpRequest, request);
#pragma warning disable IDISP001 // Ownership transfers to StorageRangeHelper.FromHttpResponseAsync.
            var response = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
            var fallbackVersion = response.Headers.ETag is null
                ? TryGetHeader(response, Sha256ChecksumHeaderName)
                  ?? TryGetHeader(response, "X-Checksum-Sha1")
                : null;
            return await StorageRangeHelper.FromHttpResponseAsync(
                    response,
                    request.Range,
                    supportsRange: true,
                    StoreName,
                    normalizedKey,
                    cancellationToken,
                    versionOverride: fallbackVersion)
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
        var artifactUri = BuildArtifactUri(_collectionUri, normalizedKey);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, artifactUri);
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

    internal static string? TryGetHeader(
        HttpResponseMessage response,
        string headerName)
    {
        return response.Headers.TryGetValues(headerName, out var values)
            ? values.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v))?.Trim()
            : null;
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
                "Expected an absolute Artifactory base URI without embedded credentials, query, or fragment.",
                nameof(baseUri));
        }

        var isHttps = string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps
            && !(allowInsecureHttp && isHttp))
        {
            throw new ArgumentException(
                "Artifactory base URI must use HTTPS unless AllowInsecureHttp is explicitly enabled.",
                nameof(baseUri));
        }

        var normalized = baseUri.AbsoluteUri;
#pragma warning disable MA0001 // EndsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        return normalized.EndsWith('/') ? baseUri : new Uri($"{normalized}/", UriKind.Absolute);
#pragma warning restore MA0001
    }

    internal static string ValidateRepository(string repository)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        var trimmed = repository.Trim();
        if (trimmed is "." or ".."
            || trimmed.Contains('/', StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains('\0', StringComparison.Ordinal)
            || trimmed.Contains(';', StringComparison.Ordinal)
            || trimmed.Contains('?', StringComparison.Ordinal)
            || trimmed.Contains('#', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Configure a valid single-segment Artifactory repository key.",
                nameof(repository));
        }

        return trimmed;
    }

    internal static string[] ParsePrefixSegments(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.Length == 0)
        {
            return [];
        }

        if (prefix.Contains('\0', StringComparison.Ordinal)
            || prefix.Contains('\\', StringComparison.Ordinal)
            || prefix.Contains(';', StringComparison.Ordinal)
            || prefix.Contains('?', StringComparison.Ordinal)
            || prefix.Contains('#', StringComparison.Ordinal))
        {
            throw new ArgumentException("Configure a valid Artifactory relative prefix path.", nameof(prefix));
        }

        var segments = prefix.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(static segment => segment is "." or ".."))
        {
            throw new ArgumentException(
                "Artifactory prefix path cannot contain relative navigation segments.",
                nameof(prefix));
        }

        return segments;
    }

    internal static Uri BuildCollectionUri(
        Uri baseUri,
        string repository,
        string[] prefixSegments)
    {
        var current = new Uri(baseUri, $"{Uri.EscapeDataString(repository)}/");
        foreach (var segment in prefixSegments)
        {
            current = new Uri(current, $"{Uri.EscapeDataString(segment)}/");
        }

        return current;
    }

    internal static Uri BuildArtifactUri(
        Uri collectionUri,
        string normalizedKey)
    {
        var escaped = string.Join('/', normalizedKey.Split('/').Select(Uri.EscapeDataString));
        return new Uri(collectionUri, escaped);
    }

    private static async Task<string?> ResolveVersionAsync(
        HttpResponseMessage response,
        string? computedSha256,
        CancellationToken token)
    {
        if (response.Headers.ETag?.Tag is { Length: > 0 } etag)
        {
            return etag;
        }

        if (TryGetHeader(response, Sha256ChecksumHeaderName) is { Length: > 0 } headerSha256)
        {
            return headerSha256;
        }

        var bodyChecksum = await TryReadBodyChecksumAsync(response, token).ConfigureAwait(false);
        return bodyChecksum ?? computedSha256;
    }

    private static async Task<string?> TryReadBodyChecksumAsync(
        HttpResponseMessage response,
        CancellationToken token)
    {
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        try
        {
            var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                using var doc = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("checksums", out var checksums)
                    && checksums.ValueKind == JsonValueKind.Object)
                {
                    if (checksums.TryGetProperty("sha256", out var sha256El)
                        && sha256El.ValueKind == JsonValueKind.String
                        && sha256El.GetString() is { Length: > 0 } bodySha256)
                    {
                        return bodySha256;
                    }

                    if (checksums.TryGetProperty("sha1", out var sha1El)
                        && sha1El.ValueKind == JsonValueKind.String
                        && sha1El.GetString() is { Length: > 0 } bodySha1)
                    {
                        return bodySha1;
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            _ = ex;
        }

        return null;
    }

    private static KeyValuePair<string, string>[] ValidateProperties(IReadOnlyDictionary<string, string>? properties)
    {
        if (properties is null
            || properties.Count == 0)
        {
            return [];
        }

        var result = new KeyValuePair<string, string>[properties.Count];
        var index = 0;
        foreach (var (key, value) in properties)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            ArgumentNullException.ThrowIfNull(value);
            if (key.Contains(';', StringComparison.Ordinal)
                || key.Contains('=', StringComparison.Ordinal)
                || key.Contains('/', StringComparison.Ordinal)
                || key.Contains('\r', StringComparison.Ordinal)
                || key.Contains('\n', StringComparison.Ordinal)
                || value.Contains('\r', StringComparison.Ordinal)
                || value.Contains('\n', StringComparison.Ordinal))
            {
                throw new ArgumentException($"Invalid Artifactory matrix property '{key}'.", nameof(properties));
            }

            result[index++] = new KeyValuePair<string, string>(key, value);
        }

        return result;
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken token)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var artifactUri = BuildArtifactUri(_collectionUri, key);
        var extraProperties = ValidateProperties(request.Metadata);

        try
        {
            if (!request.Overwrite && _preventOverwrite)
            {
                await EnsureDoesNotExistAsync(artifactUri, key, token).ConfigureAwait(false);
            }

            var sha256Hex = await ComputeSha256IfEnabledAsync(source, token).ConfigureAwait(false);
            var deployUri = AppendMatrixProperties(artifactUri, request.ContentType, extraProperties);

            using var putRequest = new HttpRequestMessage(HttpMethod.Put, deployUri)
            {
                Content = new ProgressStreamContent(source, request.Length, request.ContentType, progress),
            };

            if (sha256Hex is not null)
            {
                putRequest.Headers.TryAddWithoutValidation(Sha256ChecksumHeaderName, sha256Hex);
            }

            using var putResponse = await SendAsync(putRequest, token).ConfigureAwait(false);
            EnsureHttpSuccess(putResponse, key);

            var version = await ResolveVersionAsync(putResponse, sha256Hex, token).ConfigureAwait(false);
            return new StorageWriteReceipt(key, version);
        }
        catch (HttpRequestException ex)
        {
            throw MapHttpRequestException(ex, key);
        }
    }

    private async Task EnsureDoesNotExistAsync(
        Uri artifactUri,
        string key,
        CancellationToken token)
    {
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, artifactUri);
        using var headResponse = await SendAsync(headRequest, token).ConfigureAwait(false);
        if (headResponse.StatusCode == HttpStatusCode.OK)
        {
            throw new StorageException(
                StorageError.AlreadyExists,
                $"Artifact '{key}' already exists in Artifactory.",
                storeName: StoreName,
                objectKey: key);
        }

        if (headResponse.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureHttpSuccess(headResponse, key);
        }
    }

    private async Task<string?> ComputeSha256IfEnabledAsync(
        Stream source,
        CancellationToken token)
    {
        if (!_includeSha256Checksum)
        {
            return null;
        }

        var origin = source.Position;
        var hash = await SHA256.HashDataAsync(source, token).ConfigureAwait(false);
        source.Position = origin;
        return Convert.ToHexStringLower(hash);
    }

    private Uri AppendMatrixProperties(
        Uri artifactUri,
        string contentType,
        KeyValuePair<string, string>[] extraProperties)
    {
        if (!_includeMimeTypeProperty
            && _properties.Length == 0
            && extraProperties.Length == 0)
        {
            return artifactUri;
        }

        var sb = new StringBuilder(artifactUri.AbsoluteUri);
        if (_includeMimeTypeProperty && !string.IsNullOrWhiteSpace(contentType))
        {
            sb.Append(";upload.mime-type=");
            sb.Append(Uri.EscapeDataString(contentType));
        }

        for (var i = 0; i < _properties.Length; i++)
        {
            sb.Append(';');
            sb.Append(Uri.EscapeDataString(_properties[i].Key));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(_properties[i].Value));
        }

        for (var i = 0; i < extraProperties.Length; i++)
        {
            sb.Append(';');
            sb.Append(Uri.EscapeDataString(extraProperties[i].Key));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(extraProperties[i].Value));
        }

        return new Uri(sb.ToString(), UriKind.Absolute);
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
                $"Artifactory request failed with HTTP {(int)response.StatusCode} ({response.StatusCode})."),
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

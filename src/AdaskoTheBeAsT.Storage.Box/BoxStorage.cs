using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.Box;

/// <summary>
/// Unified Box <see cref="IReadStorage"/> and <see cref="IWriteStorage"/> implementation supporting direct multipart
/// uploads, chunked upload sessions with SHA-1 digests, 202 polling, secure 302 CDN redirects without leaking bearer
/// tokens, HTTP byte ranges, and ETag-checked deletes.
/// </summary>
public sealed class BoxStorage
    : IReadStorage,
        IWriteStorage
{
    private const string UploadApiBase = "https://upload.box.com/api/2.0/files";
    private const string ApiBase = "https://api.box.com/2.0/files";
    private const int MaxRetries = 5;

    private readonly HttpClient _client;
    private readonly OAuthStorageTransport _transport;
    private readonly string _folderId;
    private readonly long _chunkedUploadThresholdBytes;

    public BoxStorage(
        HttpClient client,
        BoxStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentNullException.ThrowIfNull(options.AccessTokenProvider);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.ChunkedUploadThresholdBytes);

        StoreName = options.StoreName;
        _client = client;
        _transport = new OAuthStorageTransport(client, options.AccessTokenProvider);
        _folderId = ValidateNumericFolderId(options.FolderId);
        _chunkedUploadThresholdBytes = options.ChunkedUploadThresholdBytes;
    }

    public string StoreName { get; }

    public string ProviderName => nameof(Box);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var fileId = ValidateBoxObjectId(objectKey);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/{fileId}");
        using var response = await SendMappedAsync(request, fileId, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrow(response, fileId, isWrite: false);

        using var json = await ReadJsonMappedAsync(response, fileId, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        long? size = null;
        if (root.TryGetProperty(nameof(size), out var sizeProp)
            && sizeProp.TryGetInt64(out var parsedSize)
            && parsedSize >= 0)
        {
            size = parsedSize;
        }

        var etag = root.TryGetProperty("etag", out var etagProp) && etagProp.ValueKind == JsonValueKind.String
            ? etagProp.GetString()
            : null;
        DateTimeOffset? modified = null;
        if (root.TryGetProperty("modified_at", out var modProp)
            && modProp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                modProp.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedMod))
        {
            modified = parsedMod;
        }

        return new StorageObjectMetadata(
            StoreName,
            fileId,
            Length: size,
            Version: string.IsNullOrWhiteSpace(etag) ? null : etag,
            LastModified: modified);
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        EnsureCleanClientHeaders();

        var fileId = ValidateBoxObjectId(request.ObjectKey);
#pragma warning disable IDISP001 // Ownership of response transfers to StorageReadResult via StorageRangeHelper.FromHttpResponseAsync.
        var response = await SendDownloadRequestWithRetryAsync(fileId, request, cancellationToken)
            .ConfigureAwait(false);
#pragma warning restore IDISP001
        string? redirectEtag = null;

        if (response.StatusCode == HttpStatusCode.Found)
        {
            Uri downloadUri;
            try
            {
                redirectEtag = response.Headers.ETag?.ToString();
                downloadUri = RequireTrustedDownloadUri(response.Headers.Location, fileId);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            response.Dispose();
#pragma warning disable IDISP001 // Ownership of CDN response transfers to StorageReadResult.
            response = await SendCdnDownloadAsync(downloadUri, request.Range, fileId, cancellationToken)
                .ConfigureAwait(false);
#pragma warning restore IDISP001
        }

        return await StorageRangeHelper.FromHttpResponseAsync(
                response,
                request.Range,
                supportsRange: true,
                StoreName,
                fileId,
                cancellationToken,
                versionOverride: response.Headers.ETag?.ToString() ?? redirectEtag)
            .ConfigureAwait(false);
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
        CancellationToken cancellationToken = default) =>
        WriteCoreAsync(request, source, progress, cancellationToken);

    public async Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var fileId = ValidateBoxObjectId(receipt.Id);
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{ApiBase}/{fileId}");
        if (!string.IsNullOrWhiteSpace(receipt.Version))
        {
            if (receipt.Version.Contains('\r', StringComparison.Ordinal)
                || receipt.Version.Contains('\n', StringComparison.Ordinal))
            {
                throw new StorageException(
                    StorageError.InvalidRequest,
                    "Box ETag cannot contain line breaks.",
                    storeName: StoreName,
                    objectKey: fileId);
            }

            request.Headers.TryAddWithoutValidation("If-Match", receipt.Version);
        }

        using var response = await SendMappedAsync(request, fileId, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        EnsureSuccessOrThrow(response, fileId, isWrite: false);
    }

    private static string ValidateNumericFolderId(string folderId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        if (!folderId.All(char.IsAsciiDigit))
        {
            throw new ArgumentException("Expected a numeric Box folder identifier.", nameof(folderId));
        }

        return folderId;
    }

    private static TimeSpan ComputeRetryDelay(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } retryAfter && retryAfter > TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(Math.Min(retryAfter.TotalMilliseconds, 5000))
            : TimeSpan.FromMilliseconds(250);

    private static Task DelayForRetryAfterAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken) =>
        Task.Delay(ComputeRetryDelay(response), cancellationToken);

    private Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        return request.Length < _chunkedUploadThresholdBytes
            ? WriteDirectAsync(normalizedKey, request, source, progress, cancellationToken)
            : WriteChunkedAsync(normalizedKey, request, source, progress, cancellationToken);
    }

    private async Task<StorageWriteReceipt> WriteDirectAsync(
        string objectKey,
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var attributesJson = JsonSerializer.Serialize(
            new
            {
                name = objectKey,
                parent = new
                {
                    id = _folderId,
                },
            });

        using var multipart = new MultipartFormDataContent();
        using var attributesContent = new StringContent(attributesJson, Encoding.UTF8, "application/json");
        multipart.Add(attributesContent, "attributes");
        using var fileContent = new BoxProgressStreamContent(source, request.Length, request.ContentType, progress);
        multipart.Add(fileContent, "file", objectKey);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{UploadApiBase}/content")
        {
            Content = multipart,
        };
        using var response = await SendMappedAsync(httpRequest, objectKey, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrow(response, objectKey, isWrite: true);
        using var json = await ReadJsonMappedAsync(response, objectKey, cancellationToken).ConfigureAwait(false);
        return ReadReceipt(json.RootElement, objectKey);
    }

    private async Task<StorageWriteReceipt> WriteChunkedAsync(
        string objectKey,
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var session = await CreateUploadSessionAsync(objectKey, request.Length, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var parts = new List<JsonElement>();
#pragma warning disable S4790 // SHA-1 is required by the Box Upload Session API Digest header.
            using var wholeSha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
#pragma warning restore S4790

            await StorageStreamHelper.WriteChunksAsync(
                    source,
                    request.Length,
                    session.PartSize,
                    async (
                        offset,
                        chunk,
                        _,
                        ct) =>
                    {
                        var part = await UploadPartAsync(
                                session.UploadPartUri,
                                objectKey,
                                offset,
                                chunk,
                                request.Length,
                                wholeSha1,
                                ct)
                            .ConfigureAwait(false);
                        parts.Add(part);
                    },
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);

            var wholeDigest = "sha=" + Convert.ToBase64String(wholeSha1.GetCurrentHash());
            return await CommitSessionAsync(session.CommitUri, objectKey, parts, wholeDigest, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await StorageStreamHelper.CleanupAsync(ct => AbortSessionAsync(session.AbortUri, objectKey, ct), error)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(int PartSize, Uri UploadPartUri, Uri CommitUri, Uri AbortUri)> CreateUploadSessionAsync(
        string objectKey,
        long length,
        CancellationToken cancellationToken)
    {
        using var create = new HttpRequestMessage(HttpMethod.Post, $"{UploadApiBase}/upload_sessions")
        {
            Content = JsonContent.Create(
                new
                {
                    folder_id = _folderId,
                    file_size = length,
                    file_name = objectKey,
                }),
        };
        using var response = await SendMappedAsync(create, objectKey, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrow(response, objectKey, isWrite: true);
        using var json = await ReadJsonMappedAsync(response, objectKey, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        _ = RequireJsonString(root, "id", objectKey);

        if (!root.TryGetProperty("part_size", out var partSizeProp)
            || !partSizeProp.TryGetInt32(out var partSize)
            || partSize <= 0)
        {
            throw new StorageException(
                StorageError.IoFailure,
                "Box upload session response did not contain a valid part_size.",
                storeName: StoreName,
                objectKey: objectKey);
        }

        if (!root.TryGetProperty("session_endpoints", out var endpoints)
            || endpoints.ValueKind != JsonValueKind.Object)
        {
            throw new StorageException(
                StorageError.IoFailure,
                "Box upload session response did not contain session_endpoints.",
                storeName: StoreName,
                objectKey: objectKey);
        }

        var uploadPartUri = RequireTrustedUploadUri(RequireJsonString(endpoints, "upload_part", objectKey), objectKey);
        var commitUri = RequireTrustedUploadUri(RequireJsonString(endpoints, "commit", objectKey), objectKey);
        var abortUri = RequireTrustedUploadUri(RequireJsonString(endpoints, "abort", objectKey), objectKey);
        return (partSize, uploadPartUri, commitUri, abortUri);
    }

    private async Task<JsonElement> UploadPartAsync(
        Uri uploadPartUri,
        string objectKey,
        long offset,
        ArraySegment<byte> chunk,
        long totalLength,
        IncrementalHash wholeSha1,
        CancellationToken cancellationToken)
    {
        var span = chunk.AsSpan();
        wholeSha1.AppendData(span);
#pragma warning disable CA5350, S4790 // SHA-1 is required by the Box Upload Session API Digest header.
        var partDigest = "sha=" + Convert.ToBase64String(SHA1.HashData(span));
#pragma warning restore CA5350, S4790

        using var request = new HttpRequestMessage(HttpMethod.Put, uploadPartUri)
        {
            Content = new ByteArrayContent(chunk.Array!, chunk.Offset, chunk.Count),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentRange =
            new ContentRangeHeaderValue(offset, offset + chunk.Count - 1, totalLength);
        request.Headers.TryAddWithoutValidation("Digest", partDigest);

        using var response = await SendMappedAsync(request, objectKey, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrow(response, objectKey, isWrite: true);
        using var json = await ReadJsonMappedAsync(response, objectKey, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("part", out var part)
            || part.ValueKind != JsonValueKind.Object)
        {
            throw new StorageException(
                StorageError.IoFailure,
                "Box part upload response did not contain a part descriptor.",
                storeName: StoreName,
                objectKey: objectKey);
        }

        return part.Clone();
    }

    private async Task<StorageWriteReceipt> CommitSessionAsync(
        Uri commitUri,
        string objectKey,
        List<JsonElement> parts,
        string wholeDigest,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            using var commit = new HttpRequestMessage(HttpMethod.Post, commitUri)
            {
                Content = JsonContent.Create(
                    new
                    {
                        parts,
                    }),
            };
            commit.Headers.TryAddWithoutValidation("Digest", wholeDigest);

            using var response = await SendMappedAsync(commit, objectKey, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Accepted
                && attempt < MaxRetries)
            {
                await DelayForRetryAfterAsync(response, cancellationToken).ConfigureAwait(false);
                continue;
            }

            EnsureSuccessOrThrow(response, objectKey, isWrite: true);
            using var json = await ReadJsonMappedAsync(response, objectKey, cancellationToken).ConfigureAwait(false);
            return ReadReceipt(json.RootElement, objectKey);
        }

        throw new StorageException(
            StorageError.Unavailable,
            "Box did not complete committing the chunked upload session.",
            storeName: StoreName,
            objectKey: objectKey);
    }

    private async Task AbortSessionAsync(
        Uri abortUri,
        string objectKey,
        CancellationToken cancellationToken)
    {
        using var abort = new HttpRequestMessage(HttpMethod.Delete, abortUri);
        using var response = await SendMappedAsync(abort, objectKey, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return;
        }

        EnsureSuccessOrThrow(response, objectKey, isWrite: false);
    }

    private async Task<HttpResponseMessage> SendDownloadRequestWithRetryAsync(
        string fileId,
        StorageReadRequest request,
        CancellationToken cancellationToken)
    {
        var endpoint = $"{ApiBase}/{fileId}/content";
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            using var apiRequest = new HttpRequestMessage(HttpMethod.Get, endpoint);
            StorageRangeHelper.ApplyRangeAndIfMatch(apiRequest, request);
            var attemptResponse = await SendMappedAsync(apiRequest, fileId, cancellationToken).ConfigureAwait(false);
            if (attemptResponse.StatusCode == HttpStatusCode.Accepted
                && attempt < MaxRetries)
            {
                var delay = ComputeRetryDelay(attemptResponse);
                attemptResponse.Dispose();
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

#pragma warning disable IDISP011 // Disposed only when retrying 202 Accepted; returned instance is live.
            return attemptResponse;
#pragma warning restore IDISP011
        }

        throw new StorageException(
            StorageError.Unavailable,
            "Box did not provide a download response.",
            storeName: StoreName,
            objectKey: fileId);
    }

    private async Task<HttpResponseMessage> SendCdnDownloadAsync(
        Uri downloadUri,
        StorageByteRange? range,
        string fileId,
        CancellationToken cancellationToken)
    {
        try
        {
            // Never attach Box OAuth Authorization to the preauthenticated download URL.
            using var contentRequest = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            StorageRangeHelper.ApplyRange(contentRequest, range);
            return await _client.SendAsync(contentRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new StorageException(
                StorageError.Unavailable,
                "Failed to download content from Box CDN.",
                storeName: StoreName,
                objectKey: fileId,
                innerException: ex);
        }
    }

    private StorageWriteReceipt ReadReceipt(
        JsonElement root,
        string objectKey)
    {
        if (!root.TryGetProperty("entries", out var entries)
            || entries.ValueKind != JsonValueKind.Array
            || entries.GetArrayLength() < 1
            || entries[0].ValueKind != JsonValueKind.Object)
        {
            throw new StorageException(
                StorageError.IoFailure,
                "Box did not return an uploaded file entry.",
                storeName: StoreName,
                objectKey: objectKey);
        }

        var entry = entries[0];
        var id = RequireJsonString(entry, "id", objectKey);
        string? etag = null;
        if (entry.TryGetProperty(nameof(etag), out var etagProp)
            && etagProp.ValueKind == JsonValueKind.String)
        {
            etag = etagProp.GetString();
        }

        return new StorageWriteReceipt(id, string.IsNullOrWhiteSpace(etag) ? null : etag);
    }

    private void EnsureCleanClientHeaders()
    {
        if (_client.DefaultRequestHeaders.Contains("Authorization")
            || _client.DefaultRequestHeaders.Contains("Cookie"))
        {
            throw new InvalidOperationException(
                "Configure the Box HttpClient without default Authorization or Cookie headers.");
        }
    }

    private Uri RequireTrustedUploadUri(
        string value,
        string objectKey)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.Port != 443
            || uri.UserInfo.Length != 0
            || !string.Equals(uri.Host, "upload.box.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(
                StorageError.IoFailure,
                "Box returned an untrusted upload session endpoint URL.",
                storeName: StoreName,
                objectKey: objectKey);
        }

        return uri;
    }

    private Uri RequireTrustedDownloadUri(
        Uri? uri,
        string fileId) =>
        uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 }
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? uri
            : throw new StorageException(
                StorageError.IoFailure,
                "Box did not return a trusted HTTPS download URL.",
                storeName: StoreName,
                objectKey: fileId);

    private string ValidateBoxObjectId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)
            || !id.All(char.IsAsciiDigit))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Expected a numeric Box file identifier.",
                storeName: StoreName,
                objectKey: id ?? string.Empty);
        }

        return id;
    }

    private async Task<HttpResponseMessage> SendMappedAsync(
        HttpRequestMessage request,
        string objectKey,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new StorageException(
                StorageError.Unavailable,
                "Failed to communicate with Box.",
                storeName: StoreName,
                objectKey: objectKey,
                innerException: ex);
        }
    }

    private async Task<JsonDocument> ReadJsonMappedAsync(
        HttpResponseMessage response,
        string objectKey,
        CancellationToken cancellationToken)
    {
        try
        {
            return await OAuthStorageTransport.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or HttpRequestException)
        {
            throw new StorageException(
                StorageError.IoFailure,
                "Failed to parse Box API response.",
                storeName: StoreName,
                objectKey: objectKey,
                innerException: ex);
        }
    }

    private string RequireJsonString(
        JsonElement json,
        string propertyName,
        string objectKey)
    {
        try
        {
            return OAuthStorageTransport.RequireString(json, propertyName);
        }
        catch (InvalidDataException ex)
        {
            throw new StorageException(
                StorageError.IoFailure,
                ex.Message,
                storeName: StoreName,
                objectKey: objectKey,
                innerException: ex);
        }
    }

    private void EnsureSuccessOrThrow(
        HttpResponseMessage response,
        string objectKey,
        bool isWrite)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var error = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StorageError.Unauthorized,
            HttpStatusCode.NotFound => StorageError.NotFound,
            HttpStatusCode.PreconditionFailed => StorageError.PreconditionFailed,
            HttpStatusCode.Conflict when isWrite => StorageError.AlreadyExists,
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway
                or HttpStatusCode.GatewayTimeout => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        throw new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Box API request failed with HTTP {(int)response.StatusCode}."),
            storeName: StoreName,
            objectKey: objectKey);
    }
}

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.Dropbox;

/// <summary>
/// Unified Dropbox <see cref="IReadStorage"/> and <see cref="IWriteStorage"/> implementation using Dropbox upload
/// sessions, streaming content downloads with byte ranges, revision extraction, and revision-pinned rollback deletes.
/// </summary>
/// <remarks>Use a trusted <see cref="HttpClient"/> with automatic redirects disabled and a token scoped to the target folder.</remarks>
public sealed class DropboxStorage
    : IReadStorage,
        IWriteStorage
{
    private const string UploadSessionBase = "https://content.dropboxapi.com/2/files/upload_session/";
    private const string DownloadEndpoint = "https://content.dropboxapi.com/2/files/download";
    private const string GetMetadataEndpoint = "https://api.dropboxapi.com/2/files/get_metadata";
    private const string DeleteEndpoint = "https://api.dropboxapi.com/2/files/delete_v2";
    private const int ChunkSizeBytes = 8 * 1024 * 1024;

    private readonly OAuthStorageTransport _transport;
    private readonly string _folder;

    public DropboxStorage(
        HttpClient client,
        DropboxStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentNullException.ThrowIfNull(options.AccessTokenProvider);

        StoreName = options.StoreName;
        _folder = NormalizeFolder(options.Folder);
        _transport = new OAuthStorageTransport(client, options.AccessTokenProvider);
    }

    public string StoreName { get; }

    public string ProviderName => nameof(Dropbox);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var path = ResolveReadPath(objectKey);
        using var request = new HttpRequestMessage(HttpMethod.Post, GetMetadataEndpoint)
        {
            Content = JsonContent.Create(
                new
                {
                    path,
                }),
        };

        using var response = await SendMappedAsync(request, objectKey, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict
            && await IsNotFoundConflictAsync(response, cancellationToken).ConfigureAwait(false))
        {
            throw new StorageException(
                StorageError.NotFound,
                "The requested Dropbox object was not found.",
                storeName: StoreName,
                objectKey: objectKey);
        }

        EnsureSuccessOrThrow(response, objectKey, isWrite: false);
        using var json = await ReadJsonMappedAsync(response, objectKey, cancellationToken).ConfigureAwait(false);
        ParseMetadataElement(json.RootElement, out var rev, out var serverModified, out var size);

        return new StorageObjectMetadata(
            StoreName,
            objectKey,
            Length: size,
            Version: rev,
            LastModified: serverModified);
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var path = ResolveReadPath(request.ObjectKey);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, DownloadEndpoint);
        httpRequest.Headers.Add(
            "Dropbox-API-Arg",
            JsonSerializer.Serialize(
                new
                {
                    path,
                }));
        StorageRangeHelper.ApplyRange(httpRequest, request.Range);

#pragma warning disable IDISP001 // Ownership of response transfers to StorageReadResult via StorageRangeHelper.FromHttpResponseAsync.
        var response = await SendMappedAsync(httpRequest, request.ObjectKey, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
        string? rev = null;
        DateTimeOffset? serverModified = null;
        long? totalSize = null;
        try
        {
            if (response.StatusCode == HttpStatusCode.Conflict
                && await IsNotFoundConflictAsync(response, cancellationToken).ConfigureAwait(false))
            {
                throw new StorageException(
                    StorageError.NotFound,
                    "The requested Dropbox object was not found.",
                    storeName: StoreName,
                    objectKey: request.ObjectKey);
            }

            if (response.IsSuccessStatusCode)
            {
                ParseApiResultHeader(response, out rev, out serverModified, out totalSize);
                VerifyIfMatch(request, response, rev);
            }
        }
        catch
        {
            response.Dispose();
            throw;
        }

        return await StorageRangeHelper.FromHttpResponseAsync(
                response,
                request.Range,
                supportsRange: true,
                StoreName,
                request.ObjectKey,
                cancellationToken,
                versionOverride: rev,
                lastModifiedOverride: serverModified,
                lengthOverride: request.Range.HasValue ? null : totalSize)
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
        using var request = BuildDeleteRequest(receipt);
        using var response = await SendMappedAsync(request, receipt.Id, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict
            && await IsNotFoundConflictAsync(response, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        EnsureSuccessOrThrow(response, receipt.Id, isWrite: false);
    }

    private static HttpRequestMessage BuildSessionRequest<T>(
        string route,
        T arguments,
        HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, UploadSessionBase + route)
        {
            Content = content,
        };
        request.Headers.Add("Dropbox-API-Arg", JsonSerializer.Serialize(arguments));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return request;
    }

    private static string NormalizeFolder(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (folder.Length > 0
#pragma warning disable MA0001 // StartsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
            && (!folder.StartsWith('/')
#pragma warning restore MA0001
                || folder.Contains('\0', StringComparison.Ordinal)
                || folder.Split('/')
                    .Any(static segment =>
                        string.Equals(segment, ".", StringComparison.Ordinal)
                        || string.Equals(segment, "..", StringComparison.Ordinal))))
        {
            throw new ArgumentException("Configure an absolute Dropbox folder.", nameof(folder));
        }

        return folder.TrimEnd('/');
    }

    private static async Task<bool> IsNotFoundConflictAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var root = json.RootElement;
                if (root.TryGetProperty("error", out var error)
                    && (HasNotFoundTag(error, "path") || HasNotFoundTag(error, "path_lookup")))
                {
                    return true;
                }

                if (root.TryGetProperty("error_summary", out var summary)
                    && summary.ValueKind == JsonValueKind.String
                    && summary.GetString() is { } text
                    && text.StartsWith("path/not_found", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static bool HasNotFoundTag(
        JsonElement error,
        string propertyName) =>
        error.TryGetProperty(propertyName, out var lookup)
        && lookup.TryGetProperty(".tag", out var tag)
        && tag.ValueKind == JsonValueKind.String
        && string.Equals(tag.GetString(), "not_found", StringComparison.Ordinal);

    private static void ParseApiResultHeader(
        HttpResponseMessage response,
        out string? rev,
        out DateTimeOffset? serverModified,
        out long? size)
    {
        rev = null;
        serverModified = null;
        size = null;

        if (!response.Headers.TryGetValues("Dropbox-API-Result", out var values))
        {
            return;
        }

        var raw = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            ParseMetadataElement(doc.RootElement, out rev, out serverModified, out size);
        }
#pragma warning disable CC0004 // Ignore malformed metadata header; content headers remain authoritative.
        catch (JsonException)
        {
            // Ignore malformed metadata header; content headers remain authoritative.
        }
#pragma warning restore CC0004
    }

    private static void ParseMetadataElement(
        JsonElement root,
        out string? rev,
        out DateTimeOffset? serverModified,
        out long? size)
    {
        rev = null;
        serverModified = null;
        size = null;

        if (root.TryGetProperty(nameof(rev), out var revProp)
            && revProp.ValueKind == JsonValueKind.String
            && revProp.GetString() is { Length: > 0 } parsedRev)
        {
            rev = parsedRev;
        }

        if (root.TryGetProperty("server_modified", out var modProp)
            && modProp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                modProp.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedMod))
        {
            serverModified = parsedMod;
        }

        if (root.TryGetProperty(nameof(size), out var sizeProp)
            && sizeProp.TryGetInt64(out var parsedSize)
            && parsedSize >= 0)
        {
            size = parsedSize;
        }
    }

    private static bool VersionMatches(
        string current,
        string expected)
    {
        var a = current.Trim();
        var b = expected.Trim();
        return string.Equals(a, b, StringComparison.Ordinal)
               || string.Equals(a.Trim('"'), b.Trim('"'), StringComparison.Ordinal);
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var path = $"{_folder}/{normalizedKey}";
        var sessionId = await StartSessionAsync(normalizedKey, cancellationToken).ConfigureAwait(false);
        var session = new UploadSessionContext(sessionId, path, normalizedKey, request.Overwrite);

        StorageWriteReceipt? receipt = null;
        await StorageStreamHelper.WriteChunksAsync(
                source,
                request.Length,
                ChunkSizeBytes,
                async (
                    offset,
                    chunk,
                    last,
                    ct) =>
                {
                    var finished = await SendChunkAsync(
                            session,
                            offset,
                            chunk,
                            last,
                            ct)
                        .ConfigureAwait(false);
                    if (finished is not null)
                    {
                        receipt = finished;
                    }
                },
                progress,
                cancellationToken)
            .ConfigureAwait(false);

        return receipt
               ?? throw new StorageException(
                   StorageError.IoFailure,
                   "Dropbox did not confirm the upload.",
                   storeName: StoreName,
                   objectKey: normalizedKey);
    }

    private async Task<string> StartSessionAsync(
        string objectKey,
        CancellationToken cancellationToken)
    {
        using var empty = new ByteArrayContent([]);
        using var start = BuildSessionRequest(
            "start",
            new
            {
                close = false,
            },
            empty);
        using var response = await SendMappedAsync(start, objectKey, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrow(response, objectKey, isWrite: true);
        using var json = await ReadJsonMappedAsync(response, objectKey, cancellationToken).ConfigureAwait(false);
        return RequireJsonString(json.RootElement, "session_id", objectKey);
    }

    private async Task<StorageWriteReceipt?> SendChunkAsync(
        UploadSessionContext session,
        long offset,
        ArraySegment<byte> chunk,
        bool last,
        CancellationToken cancellationToken)
    {
        var cursor = new
        {
            session_id = session.SessionId,
            offset,
        };
        var writeMode = session.Overwrite ? "overwrite" : "add";
        using var content = chunk.Count == 0
            ? new ByteArrayContent([])
            : new ByteArrayContent(chunk.Array!, chunk.Offset, chunk.Count);
        using var request = last
            ? BuildSessionRequest(
                "finish",
                new
                {
                    cursor,
                    commit = new
                    {
                        path = session.Path,
                        mode = writeMode,
                        autorename = false,
                        strict_conflict = !session.Overwrite,
                    },
                },
                content)
            : BuildSessionRequest(
                "append_v2",
                new
                {
                    cursor,
                    close = false,
                },
                content);

        using var response = await SendMappedAsync(request, session.ObjectKey, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrow(response, session.ObjectKey, isWrite: true);
        if (!last)
        {
            return null;
        }

        using var json = await ReadJsonMappedAsync(response, session.ObjectKey, cancellationToken)
            .ConfigureAwait(false);
        var id = RequireJsonString(json.RootElement, "id", session.ObjectKey);
        var rev = RequireJsonString(json.RootElement, "rev", session.ObjectKey);
        return new StorageWriteReceipt(id, rev);
    }

    private HttpRequestMessage BuildDeleteRequest(StorageWriteReceipt receipt)
    {
        if (receipt.Id.StartsWith("id:", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(receipt.Version))
            {
                throw new StorageException(
                    StorageError.InvalidRequest,
                    "A Dropbox file ID and revision are required for rollback.",
                    storeName: StoreName,
                    objectKey: receipt.Id);
            }

            return new HttpRequestMessage(HttpMethod.Post, DeleteEndpoint)
            {
                Content = JsonContent.Create(
                    new
                    {
                        path = receipt.Id,
                        parent_rev = receipt.Version,
                    }),
            };
        }

        var normalizedKey = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, receipt.Id);
        var path = $"{_folder}/{normalizedKey}";
        return new HttpRequestMessage(HttpMethod.Post, DeleteEndpoint)
        {
            Content = JsonContent.Create(
                new
                {
                    path,
                }),
        };
    }

    private string ResolveReadPath(string objectKey)
    {
        if (!string.IsNullOrWhiteSpace(objectKey)
            && objectKey.StartsWith("id:", StringComparison.Ordinal))
        {
            if (objectKey.Any(char.IsControl))
            {
                throw new StorageException(
                    StorageError.InvalidObjectKey,
                    "Dropbox file identifier cannot contain control characters.",
                    storeName: StoreName,
                    objectKey: objectKey);
            }

            return objectKey;
        }

        var normalized = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        return $"{_folder}/{normalized}";
    }

    private void VerifyIfMatch(
        StorageReadRequest request,
        HttpResponseMessage response,
        string? rev)
    {
        if (string.IsNullOrWhiteSpace(request.IfMatch)
            || string.Equals(request.IfMatch.Trim(), "*", StringComparison.Ordinal))
        {
            return;
        }

        var currentVersion = rev ?? response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(currentVersion)
            || !VersionMatches(currentVersion, request.IfMatch))
        {
            throw new StorageException(
                StorageError.PreconditionFailed,
                "The requested Dropbox file revision did not match the supplied If-Match precondition.",
                storeName: StoreName,
                objectKey: request.ObjectKey);
        }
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
                "Failed to communicate with Dropbox.",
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
                "Failed to parse Dropbox API response.",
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
            HttpStatusCode.Conflict when isWrite => StorageError.AlreadyExists,
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway
                or HttpStatusCode.GatewayTimeout => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        throw new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Dropbox API request failed with HTTP {(int)response.StatusCode}."),
            storeName: StoreName,
            objectKey: objectKey);
    }

    private readonly record struct UploadSessionContext(
        string SessionId,
        string Path,
        string ObjectKey,
        bool Overwrite);
}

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

namespace AdaskoTheBeAsT.Storage.GoogleDrive;

/// <summary>
/// Google Drive v3 storage backend implementing <see cref="IReadStorage"/> and <see cref="IWriteStorage"/>.
/// Streams 8 MiB resumable uploads, supports RFC 9110 byte ranges and If-Match reads, and rolls back by trashing file IDs.
/// </summary>
public sealed class GoogleDriveStorage
    : IReadStorage,
        IWriteStorage
{
#pragma warning disable S1075 // Official Google Drive v3 API endpoints.
    private const string DriveApi = "https://www.googleapis.com/drive/v3/files";
    private const string ResumableUploadUrl =
        "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&supportsAllDrives=true&fields=id,version";
#pragma warning restore S1075

    private const int ChunkSize = 8 * 1024 * 1024;

    private readonly OAuthStorageTransport _transport;
    private readonly string _folderId;

    public GoogleDriveStorage(
        HttpClient client,
        Func<CancellationToken, ValueTask<string>> accessToken,
        GoogleDriveStorageOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(accessToken);
        var resolved = options ?? new GoogleDriveStorageOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(resolved.StoreName);

        StoreName = resolved.StoreName;
        _folderId = resolved.FolderId ?? string.Empty;
        _transport = new OAuthStorageTransport(client, accessToken);
    }

    public GoogleDriveStorage(
        HttpClient client,
        Func<CancellationToken, ValueTask<string>> accessToken,
        string folderId)
        : this(
            client,
            accessToken,
            new GoogleDriveStorageOptions
            {
                FolderId = folderId,
            })
    {
    }

    public string StoreName { get; }

    public string ProviderName => nameof(GoogleDrive);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var fileId = ValidateFileId(objectKey);
        var endpoint =
            $"{DriveApi}/{Uri.EscapeDataString(fileId)}?supportsAllDrives=true&fields=id,name,size,mimeType,version,modifiedTime";
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrowStorageException(response, fileId);

        using var json = await OAuthStorageTransport.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        var length = TryReadInt64(root, "size");
        var contentType = TryReadString(root, "mimeType");
        var version = TryReadString(root, "version");
        var lastModified = TryReadDateTimeOffset(root, "modifiedTime");

        return new StorageObjectMetadata(
            StoreName,
            fileId,
            Length: length,
            ContentType: contentType,
            Version: version,
            LastModified: lastModified);
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var fileId = ValidateFileId(request.ObjectKey);
        var endpoint = $"{DriveApi}/{Uri.EscapeDataString(fileId)}?alt=media&supportsAllDrives=true";
        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, endpoint);
        StorageRangeHelper.ApplyRangeAndIfMatch(httpRequest, request);

#pragma warning disable IDISP001 // Ownership transfers to StorageRangeHelper.FromHttpResponseAsync and StorageReadResult.
        var response = await _transport.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
        return await StorageRangeHelper.FromHttpResponseAsync(
                response,
                request.Range,
                supportsRange: true,
                StoreName,
                fileId,
                cancellationToken)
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
        var fileId = ValidateFileId(receipt.Id);
        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"{DriveApi}/{Uri.EscapeDataString(fileId)}?supportsAllDrives=true")
        {
            Content = JsonContent.Create(
                new
                {
                    trashed = true,
                }),
        };

        using var response = await _transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccessOrThrowStorageException(response, fileId);
        }
    }

    private static string? TryReadString(
        JsonElement root,
        string name)
    {
        if (!root.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null,
        };
    }

    private static long? TryReadInt64(
        JsonElement root,
        string name)
    {
        if (!root.TryGetProperty(name, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt64(out var numeric))
        {
            return numeric;
        }

        if (prop.ValueKind == JsonValueKind.String
            && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static DateTimeOffset? TryReadDateTimeOffset(
        JsonElement root,
        string name)
    {
        var raw = TryReadString(root, name);
        if (raw is not null
            && DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var value))
        {
            return value;
        }

        return null;
    }

    private static Uri ValidateResumableSessionUri(Uri? location) =>
        location is { IsAbsoluteUri: true, Scheme: "https", Port: 443, UserInfo.Length: 0 } url
        && url.Host is "www.googleapis.com" or "content.googleapis.com"
            ? url
            : throw new InvalidDataException("Google Drive did not provide a trusted resumable upload URL.");

    private static void ValidateIntermediateRangeResponse(
        HttpResponseMessage response,
        long expectedEnd)
    {
        if ((int)response.StatusCode != 308
            || !response.Headers.TryGetValues("Range", out var ranges)
            || !RangeHeaderValue.TryParse(ranges.SingleOrDefault(), out var range)
            || !string.Equals(range.Unit, "bytes", StringComparison.Ordinal)
            || range.Ranges.SingleOrDefault() is not { From: 0 } item
            || item.To != expectedEnd)
        {
            throw new InvalidDataException("Google Drive acknowledged an unexpected upload range.");
        }
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        StorageStreamHelper.RequireSeekableLength(request, source);
        ArgumentException.ThrowIfNullOrWhiteSpace(_folderId);
        var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);

        var id = await GenerateFileIdAsync(key, cancellationToken).ConfigureAwait(false);
        var session = await InitiateResumableSessionAsync(id, key, request, cancellationToken).ConfigureAwait(false);

        StorageWriteReceipt? receipt = null;
        await StorageStreamHelper.WriteChunksAsync(
                source,
                request.Length,
                ChunkSize,
                async (
                    offset,
                    chunk,
                    last,
                    ct) =>
                {
                    receipt = await UploadChunkAsync(session, id, request, offset, chunk, last, ct)
                        .ConfigureAwait(false);
                },
                progress,
                cancellationToken)
            .ConfigureAwait(false);

        return receipt ?? throw new InvalidDataException("Google Drive did not confirm the upload.");
    }

    private async Task<string> GenerateFileIdAsync(
        string key,
        CancellationToken cancellationToken)
    {
        using var generate = new HttpRequestMessage(HttpMethod.Get, $"{DriveApi}/generateIds?count=1&space=drive");
        using var response = await _transport.SendAsync(generate, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrowStorageException(response, key);

        using var json = await OAuthStorageTransport.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("ids", out var ids)
            || ids.ValueKind != JsonValueKind.Array
            || ids.GetArrayLength() != 1
            || ids[0].ValueKind != JsonValueKind.String
            || ids[0].GetString() is not { Length: > 0 } generatedId)
        {
            throw new InvalidDataException("Google Drive did not provide an upload ID.");
        }

        return generatedId;
    }

    private async Task<Uri> InitiateResumableSessionAsync(
        string id,
        string key,
        StorageWriteRequest request,
        CancellationToken cancellationToken)
    {
        using var initiate = new HttpRequestMessage(HttpMethod.Post, ResumableUploadUrl)
        {
            Content = JsonContent.Create(
                new
                {
                    id,
                    name = key,
                    parents = new[]
                    {
                        _folderId,
                    },
                    mimeType = request.ContentType,
                }),
        };
        initiate.Headers.Add("X-Upload-Content-Type", request.ContentType);
        initiate.Headers.Add("X-Upload-Content-Length", request.Length.ToString(CultureInfo.InvariantCulture));

        using var response = await _transport.SendAsync(initiate, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrowStorageException(response, key);
        return ValidateResumableSessionUri(response.Headers.Location);
    }

    private async Task<StorageWriteReceipt?> UploadChunkAsync(
        Uri session,
        string expectedId,
        StorageWriteRequest writeRequest,
        long offset,
        ArraySegment<byte> chunk,
        bool isLast,
        CancellationToken cancellationToken)
    {
        using var content = chunk.Count == 0
            ? new ByteArrayContent([])
            : new ByteArrayContent(chunk.Array!, chunk.Offset, chunk.Count);
        content.Headers.ContentType = new MediaTypeHeaderValue(writeRequest.ContentType);
        var end = offset + chunk.Count - 1;
        if (writeRequest.Length > 0)
        {
            content.Headers.ContentRange = new ContentRangeHeaderValue(offset, end, writeRequest.Length);
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Put, session)
        {
            Content = content,
        };
        using var response = await _transport.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        if (!isLast)
        {
            ValidateIntermediateRangeResponse(response, end);
            return null;
        }

        EnsureSuccessOrThrowStorageException(response, writeRequest.ObjectKey);
        using var json = await OAuthStorageTransport.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(
                OAuthStorageTransport.RequireString(json.RootElement, "id"),
                expectedId,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException("Google Drive committed an unexpected upload ID.");
        }

        var version = TryReadString(json.RootElement, "version");
        return new StorageWriteReceipt(expectedId, string.IsNullOrWhiteSpace(version) ? null : version);
    }

    private string ValidateFileId(string objectKey)
    {
        var normalized = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        if (normalized.Contains('/', StringComparison.Ordinal)
            || normalized.Contains('?', StringComparison.Ordinal)
            || normalized.Contains('#', StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Expected a valid Google Drive file ID.",
                storeName: StoreName,
                objectKey: normalized);
        }

        return normalized;
    }

    private void EnsureSuccessOrThrowStorageException(
        HttpResponseMessage response,
        string objectKey)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var error = response.StatusCode switch
        {
            HttpStatusCode.NotFound => StorageError.NotFound,
            HttpStatusCode.Conflict => StorageError.AlreadyExists,
            HttpStatusCode.PreconditionFailed => StorageError.PreconditionFailed,
            HttpStatusCode.RequestedRangeNotSatisfiable => StorageError.RangeNotSatisfiable,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StorageError.Unauthorized,
            >= HttpStatusCode.InternalServerError => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        throw new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Google Drive request failed with HTTP {(int)response.StatusCode} for object '{objectKey}'."),
            storeName: StoreName,
            objectKey: objectKey);
    }
}

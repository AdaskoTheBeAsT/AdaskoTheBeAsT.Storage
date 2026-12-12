using System;
using System.Collections.Generic;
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
using Azure.Core;

namespace AdaskoTheBeAsT.Storage.OneDrive;

/// <summary>
/// Microsoft OneDrive (Personal and Business) storage backend implementing <see cref="IReadStorage"/> and <see cref="IWriteStorage"/>.
/// Streams 5 MiB Graph upload session fragments without leaking bearer tokens to preauthenticated URLs, follows preauthenticated
/// download redirects safely with byte-range and ETag support, and rolls back by drive item ID and ETag.
/// </summary>
public sealed class OneDriveStorage
    : IReadStorage,
        IWriteStorage
{
#pragma warning disable S1075 // Official Microsoft Graph v1.0 endpoint.
    private const string GraphRoot = "https://graph.microsoft.com/v1.0/";
#pragma warning restore S1075
    private const int FragmentSize = 16 * 320 * 1024; // 5 MiB (required multiple of 320 KiB)
    private static readonly TokenRequestContext GraphTokenContext = new(["https://graph.microsoft.com/.default"]);

    private readonly HttpClient _client;
    private readonly OAuthStorageTransport _transport;
    private readonly OneDriveDriveTarget _target;
    private readonly string[] _folderSegments;

    public OneDriveStorage(
        HttpClient client,
        Func<CancellationToken, ValueTask<string>> accessToken,
        OneDriveStorageOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(accessToken);
        var resolved = options ?? new OneDriveStorageOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(resolved.StoreName);

        StoreName = resolved.StoreName;
        _client = client;
        _transport = new OAuthStorageTransport(client, accessToken);
        _target = resolved.Target ?? OneDriveDriveTarget.Me();
        _folderSegments = ParseFolderSegments(resolved.Folder ?? string.Empty);
    }

    public OneDriveStorage(
        HttpClient client,
        TokenCredential credential,
        OneDriveStorageOptions? options = null)
        : this(client, ToAccessTokenCallback(credential), options)
    {
    }

    public string StoreName { get; }

    public string ProviderName => nameof(OneDrive);

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        EnsureCleanClientHeaders();
        var itemId = ValidateItemId(objectKey);
        var endpoint =
            $"{GraphRoot}{_target.GraphDriveRoot}/items/{Uri.EscapeDataString(itemId)}?$select=id,name,size,eTag,lastModifiedDateTime,file";
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrowStorageException(response, itemId);

        using var json = await OAuthStorageTransport.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseMetadata(json.RootElement, itemId);
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        EnsureCleanClientHeaders();

        var itemId = ValidateItemId(request.ObjectKey);
        var endpoint = $"{GraphRoot}{_target.GraphDriveRoot}/items/{Uri.EscapeDataString(itemId)}/content";
        using var graphRequest = new HttpRequestMessage(HttpMethod.Get, endpoint);
        StorageRangeHelper.ApplyRangeAndIfMatch(graphRequest, request);

#pragma warning disable IDISP001 // Ownership transfers to StorageRangeHelper.FromHttpResponseAsync or is disposed on redirect.
        var response = await _transport.SendAsync(graphRequest, cancellationToken).ConfigureAwait(false);
#pragma warning restore IDISP001
        string? redirectEtag = null;
        if (response.StatusCode == HttpStatusCode.Found)
        {
            (response, redirectEtag) = await FollowRedirectAsync(response, request.Range, cancellationToken)
                .ConfigureAwait(false);
        }

        return await StorageRangeHelper.FromHttpResponseAsync(
                response,
                request.Range,
                supportsRange: true,
                StoreName,
                itemId,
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
        EnsureCleanClientHeaders();
        var itemId = ValidateItemId(receipt.Id);
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            $"{GraphRoot}{_target.GraphDriveRoot}/items/{Uri.EscapeDataString(itemId)}");
        if (!string.IsNullOrWhiteSpace(receipt.Version))
        {
            request.Headers.IfMatch.ParseAdd(receipt.Version);
        }

        using var response = await _transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccessOrThrowStorageException(response, itemId);
        }
    }

    internal static Func<CancellationToken, ValueTask<string>> ToAccessTokenCallback(TokenCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return async cancellationToken =>
        {
            var token = await credential.GetTokenAsync(GraphTokenContext, cancellationToken).ConfigureAwait(false);
            return token.Token;
        };
    }

    private static Uri RequireTrustedHttpsUri(
        Uri? uri,
        string message) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }
            ? uri
            : throw new InvalidDataException(message);

    private static Uri RequireTrustedUploadUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
            ? RequireTrustedHttpsUri(uri, "Microsoft Graph returned an untrusted OneDrive upload session URL.")
            : throw new InvalidDataException("Microsoft Graph returned an untrusted OneDrive upload session URL.");

    private static string[] ParseFolderSegments(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (folder.Length == 0)
        {
            return [];
        }

        if (folder.Contains('\0', StringComparison.Ordinal)
            || folder.Contains('\\', StringComparison.Ordinal)
            || folder.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException("Configure a valid OneDrive folder path.", nameof(folder));
        }

        var segments = folder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(static segment =>
                string.Equals(segment, ".", StringComparison.Ordinal)
                || string.Equals(segment, "..", StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                "OneDrive folder path cannot contain relative navigation segments.",
                nameof(folder));
        }

        return segments;
    }

    private static StorageWriteReceipt ParseCommittedReceipt(JsonElement root)
    {
        var id = OAuthStorageTransport.RequireString(root, "id");
        string? etag = null;
        if (root.TryGetProperty("eTag", out var etagProp)
            && etagProp.ValueKind == JsonValueKind.String)
        {
            etag = etagProp.GetString();
        }

        return new StorageWriteReceipt(id, string.IsNullOrWhiteSpace(etag) ? null : etag);
    }

    private async Task<(HttpResponseMessage Response, string? RedirectEtag)> FollowRedirectAsync(
        HttpResponseMessage redirectResponse,
        StorageByteRange? range,
        CancellationToken cancellationToken)
    {
        Uri downloadUrl;
        string? redirectEtag;
        try
        {
            redirectEtag = redirectResponse.Headers.ETag?.ToString();
            downloadUrl = RequireTrustedHttpsUri(
                redirectResponse.Headers.Location,
                "Microsoft Graph did not return a trusted HTTPS OneDrive download URL.");
        }
        finally
        {
#pragma warning disable IDISP007 // Redirect response is always consumed and replaced by the redirected response.
            redirectResponse.Dispose();
#pragma warning restore IDISP007
        }

        // Never attach Graph Authorization to the preauthenticated download URL.
        using var contentRequest = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        StorageRangeHelper.ApplyRange(contentRequest, range);
        var next = await _client.SendAsync(contentRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        return (next, redirectEtag);
    }

    private async Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        EnsureCleanClientHeaders();
        StorageStreamHelper.RequireSeekableLength(request, source);
        var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
        var uploadUrl = await CreateUploadSessionAsync(key, request.Overwrite, cancellationToken).ConfigureAwait(false);

        try
        {
            StorageWriteReceipt? receipt = null;
            await StorageStreamHelper.WriteChunksAsync(
                    source,
                    request.Length,
                    FragmentSize,
                    async (
                        offset,
                        chunk,
                        last,
                        ct) =>
                    {
                        receipt = await UploadFragmentAsync(uploadUrl, key, request.Length, offset, chunk, last, ct)
                            .ConfigureAwait(false);
                    },
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);

            return receipt ?? throw new InvalidDataException("OneDrive did not confirm the upload.");
        }
        catch (Exception error)
        {
            await StorageStreamHelper.CleanupAsync(ct => CancelSessionAsync(uploadUrl, ct), error)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task<Uri> CreateUploadSessionAsync(
        string key,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        var encodedItemPath = BuildEncodedItemPath(key);
        var sessionEndpoint = $"{GraphRoot}{_target.GraphDriveRoot}/root:/{encodedItemPath}:/createUploadSession";
        using var create = new HttpRequestMessage(HttpMethod.Post, sessionEndpoint)
        {
            Content = JsonContent.Create(
                new
                {
                    item = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["@microsoft.graph.conflictBehavior"] = overwrite ? "replace" : "fail",
                    },
                }),
        };

        using var response = await _transport.SendAsync(create, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrThrowStorageException(response, key);
        using var json = await OAuthStorageTransport.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return RequireTrustedUploadUrl(OAuthStorageTransport.RequireString(json.RootElement, "uploadUrl"));
    }

    private async Task<StorageWriteReceipt?> UploadFragmentAsync(
        Uri uploadUrl,
        string objectKey,
        long totalLength,
        long offset,
        ArraySegment<byte> chunk,
        bool isLast,
        CancellationToken cancellationToken)
    {
        using var content = chunk.Count == 0
            ? new ByteArrayContent([])
            : new ByteArrayContent(chunk.Array!, chunk.Offset, chunk.Count);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (totalLength > 0)
        {
            content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + chunk.Count - 1, totalLength);
        }

        // Never attach Graph Authorization to the preauthenticated uploadUrl.
        using var fragment = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
        {
            Content = content,
        };
        using var response = await _client
            .SendAsync(fragment, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!isLast)
        {
            if (response.StatusCode != HttpStatusCode.Accepted)
            {
                EnsureSuccessOrThrowStorageException(response, objectKey);
                throw new InvalidDataException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"OneDrive returned unexpected status {(int)response.StatusCode} for an intermediate fragment."));
            }

            return null;
        }

        EnsureSuccessOrThrowStorageException(response, objectKey);
        using var json = await OAuthStorageTransport.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseCommittedReceipt(json.RootElement);
    }

    private async Task CancelSessionAsync(
        Uri uploadUrl,
        CancellationToken cancellationToken)
    {
        using var cancel = new HttpRequestMessage(HttpMethod.Delete, uploadUrl);
        using var response = await _client
            .SendAsync(cancel, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return;
        }

        response.EnsureSuccessStatusCode();
    }

    private StorageObjectMetadata ParseMetadata(
        JsonElement root,
        string itemId)
    {
        long? length = root.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var size)
            ? size
            : null;
        var etag = root.TryGetProperty("eTag", out var etagProp) && etagProp.ValueKind == JsonValueKind.String
            ? etagProp.GetString()
            : null;
        string? contentType = null;
        if (root.TryGetProperty("file", out var fileProp)
            && fileProp.ValueKind == JsonValueKind.Object
            && fileProp.TryGetProperty("mimeType", out var mimeProp)
            && mimeProp.ValueKind == JsonValueKind.String)
        {
            contentType = mimeProp.GetString();
        }

        DateTimeOffset? lastModified = null;
        if (root.TryGetProperty("lastModifiedDateTime", out var modProp)
            && modProp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                modProp.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            lastModified = parsed;
        }

        return new StorageObjectMetadata(
            StoreName,
            itemId,
            Length: length,
            ContentType: contentType,
            Version: etag,
            LastModified: lastModified);
    }

    private void EnsureCleanClientHeaders()
    {
        if (_client.DefaultRequestHeaders.Contains("Authorization")
            || _client.DefaultRequestHeaders.Contains("Cookie"))
        {
            throw new InvalidOperationException(
                "Configure the OneDrive HttpClient without default Authorization or Cookie headers.");
        }
    }

    private string BuildEncodedItemPath(string key)
    {
        var encodedKey = string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
        return _folderSegments.Length == 0
            ? encodedKey
            : string.Join('/', _folderSegments.Select(Uri.EscapeDataString)) + "/" + encodedKey;
    }

    private string ValidateItemId(string objectKey)
    {
        var normalized = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
        if (normalized.Contains('/', StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "Expected a single non-relative OneDrive item ID.",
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
                $"OneDrive request failed with HTTP {(int)response.StatusCode} for object '{objectKey}'."),
            storeName: StoreName,
            objectKey: objectKey);
    }
}

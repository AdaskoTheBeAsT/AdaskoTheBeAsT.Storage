using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Shared byte-range resolution and HTTP Range/Content-Range response helpers for storage backends.</summary>
public static class StorageRangeHelper
{
    public static StorageContentRange ResolveRange(
        long totalLength,
        StorageByteRange range,
        string? storeName = null,
        string? objectKey = null)
    {
        range.Validate();
        if (totalLength <= 0
            || range.From >= totalLength)
        {
            throw new StorageException(
                StorageError.RangeNotSatisfiable,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Requested byte range starting at {range.From} exceeds object length {totalLength}."),
                storeName: storeName,
                objectKey: objectKey,
                totalLength: totalLength);
        }

        var end = range.To.HasValue ? Math.Min(range.To.Value, totalLength - 1) : totalLength - 1;
        return new StorageContentRange(range.From, end, totalLength);
    }

    public static void ApplyRangeAndIfMatch(
        HttpRequestMessage request,
        StorageReadRequest read)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(read);

        if (read.Range is { } range)
        {
            request.Headers.Range = new RangeHeaderValue(range.From, range.To);
        }

        if (!string.IsNullOrWhiteSpace(read.IfMatch))
        {
            request.Headers.TryAddWithoutValidation("If-Match", read.IfMatch);
        }
    }

    public static void ApplyRange(
        HttpRequestMessage request,
        StorageByteRange? range)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (range is { } value)
        {
            request.Headers.Range = new RangeHeaderValue(value.From, value.To);
        }
    }

    public static void RejectUnsupportedIfMatch(
        StorageReadRequest request,
        string storeName,
        string normalizedKey,
        string providerName)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrWhiteSpace(request.IfMatch)
            && !string.Equals(request.IfMatch.Trim(), "*", StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageError.PreconditionFailed,
                $"{providerName} storage does not track ETags to satisfy an If-Match precondition.",
                storeName: storeName,
                objectKey: normalizedKey);
        }
    }

    public static StorageContentRange? ParseContentRange(ContentRangeHeaderValue? header)
    {
        if (header is null
            || !string.Equals(header.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            || !header.From.HasValue
            || !header.To.HasValue
            || !header.Length.HasValue)
        {
            return null;
        }

        return new StorageContentRange(header.From.Value, header.To.Value, header.Length.Value);
    }

    public static StorageContentRange? ParseContentRange(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !ContentRangeHeaderValue.TryParse(raw, out var parsed))
        {
            return null;
        }

        return ParseContentRange(parsed);
    }

#pragma warning disable S107 // Public helper preserves optional override parameters for HTTP providers.
    public static async Task<StorageReadResult> FromHttpResponseAsync(
        HttpResponseMessage response,
        StorageByteRange? requestedRange,
        bool supportsRange,
        string storeName,
        string objectKey,
        CancellationToken cancellationToken,
        string? versionOverride = null,
        DateTimeOffset? lastModifiedOverride = null,
        long? lengthOverride = null)
#pragma warning restore S107
    {
        ArgumentNullException.ThrowIfNull(response);

        try
        {
            EnsureSuccessResponse(response, requestedRange, storeName, objectKey);

            var contentRange = response.StatusCode == HttpStatusCode.PartialContent
                ? ParseContentRange(response.Content.Headers.ContentRange)
                : null;
            var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var length = contentRange?.Length ?? response.Content.Headers.ContentLength ?? lengthOverride;
            var contentType = response.Content.Headers.ContentType?.MediaType;
            var version = versionOverride ?? response.Headers.ETag?.ToString();
            var lastModified = lastModifiedOverride ?? response.Content.Headers.LastModified;
            var metadata = new StorageObjectMetadata(
                storeName,
                objectKey,
                Length: contentRange?.TotalLength ?? length,
                ContentType: contentType,
                Version: version,
                LastModified: lastModified);

            return new StorageReadResult(
                content,
                length: length,
                contentType: contentType,
                version: version,
                lastModified: lastModified,
                contentRange: contentRange,
                supportsRange: supportsRange,
                metadata: metadata,
                dispose: response.Dispose);
        }
        catch
        {
#pragma warning disable IDISP007 // Ownership of response transfers to StorageReadResult on success, so clean up on error.
            response.Dispose();
#pragma warning restore IDISP007
            throw;
        }
    }

    private static void EnsureSuccessResponse(
        HttpResponseMessage response,
        StorageByteRange? requestedRange,
        string storeName,
        string objectKey)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                throw new StorageException(
                    StorageError.NotFound,
                    "The requested object was not found.",
                    storeName: storeName,
                    objectKey: objectKey);
            case HttpStatusCode.PreconditionFailed:
                throw new StorageException(
                    StorageError.PreconditionFailed,
                    "The requested object version did not match the supplied If-Match precondition.",
                    storeName: storeName,
                    objectKey: objectKey);
            case HttpStatusCode.RequestedRangeNotSatisfiable:
                throw new StorageException(
                    StorageError.RangeNotSatisfiable,
                    "The requested byte range is not satisfiable.",
                    storeName: storeName,
                    objectKey: objectKey,
                    totalLength: response.Content.Headers.ContentRange?.Length);
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                throw new StorageException(
                    StorageError.Unauthorized,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Access denied while reading object '{objectKey}' (HTTP {(int)response.StatusCode})."),
                    storeName: storeName,
                    objectKey: objectKey);
            default:
                break;
        }

        if (requestedRange.HasValue)
        {
            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                if (response.IsSuccessStatusCode)
                {
                    throw new StorageException(
                        StorageError.UnsupportedRange,
                        "The storage endpoint did not return 206 Partial Content for the requested byte range.",
                        storeName: storeName,
                        objectKey: objectKey);
                }

                response.EnsureSuccessStatusCode();
            }
        }
        else if (response.StatusCode != HttpStatusCode.OK)
        {
            response.EnsureSuccessStatusCode();
        }
    }
}

using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Shared HTTP handler, base URI normalization, and response status mapping helpers for HTTP storage providers.</summary>
public static class HttpStorageHelper
{
    public static SocketsHttpHandler CreateSafeHttpHandler(TimeSpan? pooledConnectionLifetime = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
        };
        if (pooledConnectionLifetime.HasValue)
        {
            handler.PooledConnectionLifetime = pooledConnectionLifetime.Value;
        }

        return handler;
    }

    public static Uri NormalizeBaseUri(
        Uri baseUri,
        bool allowInsecureHttp,
        string uriDescription,
        string? paramName = null,
        bool ensureTrailingSlash = true)
    {
        var resolvedParamName = paramName ?? nameof(baseUri);
        if (baseUri is null)
        {
            throw new ArgumentNullException(resolvedParamName);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(uriDescription);
        if (!baseUri.IsAbsoluteUri
            || baseUri.UserInfo.Length != 0
            || baseUri.Query.Length != 0
            || baseUri.Fragment.Length != 0)
        {
            throw new ArgumentException(
                $"Expected an absolute {uriDescription} URI without embedded credentials, query, or fragment.",
                resolvedParamName);
        }

        var isHttps = string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps
            && !(allowInsecureHttp && isHttp))
        {
            throw new ArgumentException(
                $"{uriDescription} URI must use HTTPS unless AllowInsecureHttp is explicitly enabled.",
                resolvedParamName);
        }

        if (!ensureTrailingSlash)
        {
            return baseUri;
        }

        var normalized = baseUri.AbsoluteUri;
#pragma warning disable MA0001 // EndsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        return normalized.EndsWith('/') ? baseUri : new Uri($"{normalized}/", UriKind.Absolute);
#pragma warning restore MA0001
    }

    public static Uri BuildRelativeObjectUri(
        Uri collectionUri,
        string normalizedKey)
    {
        ArgumentNullException.ThrowIfNull(collectionUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedKey);
        var escaped = string.Join('/', normalizedKey.Split('/').Select(Uri.EscapeDataString));
        return new Uri(collectionUri, escaped);
    }

    public static async Task<HttpResponseMessage> SendAuthenticatedAsync(
        HttpClient client,
        HttpRequestMessage request,
        Func<HttpRequestMessage, CancellationToken, ValueTask>? authenticateAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        if (authenticateAsync is not null)
        {
            await authenticateAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    public static void EnsureHttpSuccess(
        HttpResponseMessage response,
        string providerName,
        string storeName,
        string objectKey,
        bool isMoveConflict = false)
    {
        ArgumentNullException.ThrowIfNull(response);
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
                $"{providerName} request failed with HTTP {(int)response.StatusCode} ({response.StatusCode})."),
            storeName: storeName,
            objectKey: objectKey);
    }

    public static void EnsureCloudDriveSuccess(
        HttpResponseMessage response,
        string providerName,
        string storeName,
        string objectKey)
    {
        ArgumentNullException.ThrowIfNull(response);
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
                $"{providerName} request failed with HTTP {(int)response.StatusCode} for object '{objectKey}'."),
            storeName: storeName,
            objectKey: objectKey);
    }

    public static StorageException MapHttpRequestException(
        HttpRequestException ex,
        string storeName,
        string objectKey,
        string? message = null)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return new StorageException(
            StorageError.Unavailable,
            message ?? ex.Message,
            storeName: storeName,
            objectKey: objectKey,
            innerException: ex);
    }
}

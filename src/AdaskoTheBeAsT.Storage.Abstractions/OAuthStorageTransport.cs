using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Shared OAuth Bearer HTTP request/JSON helper for cloud-drive storage providers.</summary>
public sealed class OAuthStorageTransport(
    HttpClient client,
    Func<CancellationToken, ValueTask<string>> accessToken)
{
    private readonly HttpClient _client = client ?? throw new ArgumentNullException(nameof(client));

    private readonly Func<CancellationToken, ValueTask<string>> _accessToken =
        accessToken ?? throw new ArgumentNullException(nameof(accessToken));

    public static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            return await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<JsonDocument> ReadJsonMappedAsync(
        HttpResponseMessage response,
        string providerName,
        string storeName,
        string objectKey,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or HttpRequestException)
        {
            throw new StorageException(
                StorageError.IoFailure,
                $"Failed to parse {providerName} API response.",
                storeName: storeName,
                objectKey: objectKey,
                innerException: ex);
        }
    }

    public static string RequireString(
        JsonElement json,
        string name)
    {
        if (json.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
            && property.GetString() is { Length: > 0 } value)
        {
            return value;
        }

        throw new InvalidDataException($"The provider response did not contain '{name}'.");
    }

    public static string RequireStringMapped(
        JsonElement json,
        string propertyName,
        string storeName,
        string objectKey)
    {
        try
        {
            return RequireString(json, propertyName);
        }
        catch (InvalidDataException ex)
        {
            throw new StorageException(
                StorageError.IoFailure,
                ex.Message,
                storeName: storeName,
                objectKey: objectKey,
                innerException: ex);
        }
    }

    public static void EnsureSuccessMapped(
        HttpResponseMessage response,
        string providerName,
        string storeName,
        string objectKey,
        bool isWrite,
        bool mapPreconditionFailed = true)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var error = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StorageError.Unauthorized,
            HttpStatusCode.NotFound => StorageError.NotFound,
            HttpStatusCode.PreconditionFailed when mapPreconditionFailed => StorageError.PreconditionFailed,
            HttpStatusCode.Conflict when isWrite => StorageError.AlreadyExists,
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway
                or HttpStatusCode.GatewayTimeout => StorageError.Unavailable,
            _ => StorageError.IoFailure,
        };

        throw new StorageException(
            error,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{providerName} API request failed with HTTP {(int)response.StatusCode}."),
            storeName: storeName,
            objectKey: objectKey);
    }

    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var token = await _accessToken(cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<HttpResponseMessage> SendMappedAsync(
        HttpRequestMessage request,
        string providerName,
        string storeName,
        string objectKey,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new StorageException(
                StorageError.Unavailable,
                $"Failed to communicate with {providerName}.",
                storeName: storeName,
                objectKey: objectKey,
                innerException: ex);
        }
    }
}

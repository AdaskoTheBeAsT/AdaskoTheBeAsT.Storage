using System;
using System.Globalization;
using System.IO;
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

        throw new InvalidDataException(
            string.Create(CultureInfo.InvariantCulture, $"The provider response did not contain '{name}'."));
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
}

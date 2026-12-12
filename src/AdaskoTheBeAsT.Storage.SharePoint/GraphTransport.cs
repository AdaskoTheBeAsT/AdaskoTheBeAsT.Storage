using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Azure.Core;

namespace AdaskoTheBeAsT.Storage.SharePoint;

internal sealed class GraphTransport(
    TokenCredential credential,
    HttpClient? httpClient)
{
#pragma warning disable S1075 // Official Microsoft Graph v1.0 endpoint.
    internal static readonly Uri Endpoint = new("https://graph.microsoft.com/v1.0/");
    private static readonly TokenRequestContext TokenContext = new(["https://graph.microsoft.com/.default"]);
#pragma warning restore S1075
#pragma warning disable CC0022, IDISP004 // Process-lifetime shared HttpClient owns its SocketsHttpHandler.
    private static readonly HttpClient SharedHttp = new(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
#pragma warning restore CC0022, IDISP004

    private readonly TokenCredential _credential = credential ?? throw new ArgumentNullException(nameof(credential));
    private readonly HttpClient _http = httpClient ?? SharedHttp;

    internal static async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: cancellationToken)
                       .ConfigureAwait(false)
                   ?? throw new InvalidDataException("Microsoft Graph returned an empty response.");
        }
    }

    internal static string EscapeSegment(
        string value,
        string parameter)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be null or whitespace.", parameter);
        }

        if (string.Equals(value, ".", StringComparison.Ordinal)
            || string.Equals(value, "..", StringComparison.Ordinal)
            || value.Contains('/', StringComparison.Ordinal)
            || value.Contains('\\', StringComparison.Ordinal))
        {
            throw new ArgumentException("Expected a single non-relative path segment.", parameter);
        }

        return Uri.EscapeDataString(value);
    }

    internal async Task<HttpResponseMessage> SendGraphAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        string? ifMatch,
        CancellationToken cancellationToken,
        StorageByteRange? range = null,
        bool rawIfMatch = false)
    {
        var uri = new Uri(Endpoint, path);
        if (!string.Equals(uri.Scheme, Endpoint.Scheme, StringComparison.Ordinal)
            || !string.Equals(uri.Authority, Endpoint.Authority, StringComparison.Ordinal)
            || uri.UserInfo.Length != 0)
        {
            throw new InvalidDataException("Microsoft Graph returned a continuation URL outside its origin.");
        }

        using var request = new HttpRequestMessage(method, uri)
        {
            Content = content,
        };
        if (ifMatch is not null)
        {
            if (rawIfMatch)
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }
            else
            {
                request.Headers.IfMatch.ParseAdd(ifMatch);
            }
        }

        if (range is { } value)
        {
            request.Headers.Range = new RangeHeaderValue(value.From, value.To);
        }

        var token = await _credential.GetTokenAsync(TokenContext, cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (_http.DefaultRequestHeaders.Contains("Authorization")
            || _http.DefaultRequestHeaders.Contains("Cookie"))
        {
            throw new InvalidOperationException(
                "Configure the transport without default Authorization or Cookie headers.");
        }

        return _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }
}

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.NuGet;

/// <summary>Common authentication callbacks for <see cref="NuGetStorageOptions.AuthenticateAsync"/>.</summary>
public static class NuGetAuthentication
{
    private const string ApiKeyHeaderName = "X-NuGet-ApiKey";

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> ApiKey(string apiKey) =>
        HttpStorageAuthentication.Header(ApiKeyHeaderName, apiKey, nameof(apiKey));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> ApiKey(
        Func<CancellationToken, ValueTask<string>> apiKeyProvider) =>
        HttpStorageAuthentication.Header(
            ApiKeyHeaderName,
            apiKeyProvider,
            "The NuGet API key provider returned an empty key.",
            nameof(apiKeyProvider));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Bearer(string token) =>
        HttpStorageAuthentication.Bearer(token, nameof(token));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Bearer(
        Func<CancellationToken, ValueTask<string>> tokenProvider) =>
        HttpStorageAuthentication.Bearer(
            tokenProvider,
            "The NuGet bearer token provider returned an empty token.",
            nameof(tokenProvider));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Basic(
        string username,
        string password) =>
        HttpStorageAuthentication.Basic(username, password, nameof(NuGet));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Combine(
        params Func<HttpRequestMessage, CancellationToken, ValueTask>[] authenticators) =>
        HttpStorageAuthentication.Combine(authenticators);
}

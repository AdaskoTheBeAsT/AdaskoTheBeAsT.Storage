using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.Artifactory;

/// <summary>Common authentication callbacks for <see cref="ArtifactoryStorageOptions.AuthenticateAsync"/>.</summary>
public static class ArtifactoryAuthentication
{
    private const string ApiKeyHeaderName = "X-JFrog-Art-Api";

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> AccessToken(string token) =>
        HttpStorageAuthentication.Bearer(token, nameof(token));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> AccessToken(
        Func<CancellationToken, ValueTask<string>> tokenProvider) =>
        HttpStorageAuthentication.Bearer(
            tokenProvider,
            "The Artifactory access token provider returned an empty token.",
            nameof(tokenProvider));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> ApiKey(string apiKey) =>
        HttpStorageAuthentication.Header(ApiKeyHeaderName, apiKey, nameof(apiKey));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> ApiKey(
        Func<CancellationToken, ValueTask<string>> apiKeyProvider) =>
        HttpStorageAuthentication.Header(
            ApiKeyHeaderName,
            apiKeyProvider,
            "The Artifactory API key provider returned an empty key.",
            nameof(apiKeyProvider));

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Basic(
        string username,
        string password) =>
        HttpStorageAuthentication.Basic(username, password, nameof(Artifactory));
}

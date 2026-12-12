using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.NuGet;

/// <summary>Common authentication callbacks for <see cref="NuGetStorageOptions.AuthenticateAsync"/>.</summary>
public static class NuGetAuthentication
{
    private const string ApiKeyHeaderName = "X-NuGet-ApiKey";

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> ApiKey(string apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ValidateHeaderValue(apiKey, nameof(apiKey));
        return (
            request,
            _) =>
        {
            request.Headers.Remove(ApiKeyHeaderName);
            request.Headers.TryAddWithoutValidation(ApiKeyHeaderName, apiKey);
            return ValueTask.CompletedTask;
        };
    }

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> ApiKey(
        Func<CancellationToken, ValueTask<string>> apiKeyProvider)
    {
        ArgumentNullException.ThrowIfNull(apiKeyProvider);
        return async (
            request,
            cancellationToken) =>
        {
            var apiKey = await apiKeyProvider(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new InvalidOperationException("The NuGet API key provider returned an empty key.");
            }

            ValidateHeaderValue(apiKey, nameof(apiKeyProvider));
            request.Headers.Remove(ApiKeyHeaderName);
            request.Headers.TryAddWithoutValidation(ApiKeyHeaderName, apiKey);
        };
    }

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Bearer(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ValidateHeaderValue(token, nameof(token));
        var header = new AuthenticationHeaderValue(nameof(Bearer), token);
        return (
            request,
            _) =>
        {
            request.Headers.Authorization = header;
            return ValueTask.CompletedTask;
        };
    }

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Bearer(
        Func<CancellationToken, ValueTask<string>> tokenProvider)
    {
        ArgumentNullException.ThrowIfNull(tokenProvider);
        return async (
            request,
            cancellationToken) =>
        {
            var token = await tokenProvider(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("The NuGet bearer token provider returned an empty token.");
            }

            ValidateHeaderValue(token, nameof(tokenProvider));
            request.Headers.Authorization = new AuthenticationHeaderValue(nameof(Bearer), token);
        };
    }

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Basic(
        string username,
        string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(password);
        if (username.Contains(':', StringComparison.Ordinal)
            || username.Contains('\r', StringComparison.Ordinal)
            || username.Contains('\n', StringComparison.Ordinal)
            || password.Contains('\r', StringComparison.Ordinal)
            || password.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "NuGet Basic credentials cannot contain colons in the username or line breaks.");
        }

        var parameter = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        var header = new AuthenticationHeaderValue(nameof(Basic), parameter);
        return (
            request,
            _) =>
        {
            request.Headers.Authorization = header;
            return ValueTask.CompletedTask;
        };
    }

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Combine(
        params Func<HttpRequestMessage, CancellationToken, ValueTask>[] authenticators)
    {
        ArgumentNullException.ThrowIfNull(authenticators);
        if (authenticators.Length == 0
            || Array.Exists(authenticators, static a => a is null))
        {
            throw new ArgumentException(
                "Provide at least one non-null authenticator callback.",
                nameof(authenticators));
        }

        var copy = (Func<HttpRequestMessage, CancellationToken, ValueTask>[])authenticators.Clone();
        return async (
            request,
            cancellationToken) =>
        {
            for (var i = 0; i < copy.Length; i++)
            {
                await copy[i](request, cancellationToken).ConfigureAwait(false);
            }
        };
    }

    private static void ValidateHeaderValue(
        string value,
        string paramName)
    {
        if (value.Contains('\r', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("Authentication header values cannot contain line breaks.", paramName);
        }
    }
}

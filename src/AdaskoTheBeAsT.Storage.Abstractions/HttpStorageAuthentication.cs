using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Shared HTTP request authentication callback builders for HTTP-based storage backends.</summary>
public static class HttpStorageAuthentication
{
    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Bearer(
        string token,
        string? paramName = null)
    {
        var resolvedParamName = paramName ?? nameof(token);
        ThrowIfNullOrWhiteSpace(token, resolvedParamName);
        ValidateHeaderValue(token, resolvedParamName);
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
        Func<CancellationToken, ValueTask<string>> tokenProvider,
        string emptyTokenMessage,
        string? paramName = null)
    {
        var resolvedParamName = paramName ?? nameof(tokenProvider);
        if (tokenProvider is null)
        {
            throw new ArgumentNullException(resolvedParamName);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(emptyTokenMessage);
        return async (
            request,
            cancellationToken) =>
        {
            var token = await tokenProvider(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException(emptyTokenMessage);
            }

            ValidateHeaderValue(token, resolvedParamName);
            request.Headers.Authorization = new AuthenticationHeaderValue(nameof(Bearer), token);
        };
    }

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Header(
        string headerName,
        string value,
        string paramName = "apiKey")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(headerName);
        ThrowIfNullOrWhiteSpace(value, paramName);
        ValidateHeaderValue(value, paramName);
        return (
            request,
            _) =>
        {
            request.Headers.Remove(headerName);
            request.Headers.TryAddWithoutValidation(headerName, value);
            return ValueTask.CompletedTask;
        };
    }

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Header(
        string headerName,
        Func<CancellationToken, ValueTask<string>> valueProvider,
        string emptyValueMessage,
        string paramName = "apiKeyProvider")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(headerName);
        if (valueProvider is null)
        {
            throw new ArgumentNullException(paramName);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(emptyValueMessage);
        return async (
            request,
            cancellationToken) =>
        {
            var value = await valueProvider(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException(emptyValueMessage);
            }

            ValidateHeaderValue(value, paramName);
            request.Headers.Remove(headerName);
            request.Headers.TryAddWithoutValidation(headerName, value);
        };
    }

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Basic(
        string username,
        string password,
        string providerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        if (username.Contains(':', StringComparison.Ordinal)
            || username.Contains('\r', StringComparison.Ordinal)
            || username.Contains('\n', StringComparison.Ordinal)
            || password.Contains('\r', StringComparison.Ordinal)
            || password.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"{providerName} Basic credentials cannot contain colons in the username or line breaks.");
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

    public static void ValidateHeaderValue(
        string value,
        string paramName)
    {
        if (value is null)
        {
            throw new ArgumentNullException(paramName);
        }

        if (value.Contains('\r', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("Authentication header values cannot contain line breaks.", paramName);
        }
    }

    private static void ThrowIfNullOrWhiteSpace(
        string? value,
        string paramName)
    {
        if (value is null)
        {
            throw new ArgumentNullException(paramName);
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(
                "The value cannot be an empty string or composed entirely of whitespace.",
                paramName);
        }
    }
}

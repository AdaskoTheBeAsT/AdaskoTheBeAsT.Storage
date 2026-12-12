using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.WebDav;

/// <summary>Common authentication callbacks for <see cref="WebDavStorageOptions.AuthenticateAsync"/>.</summary>
public static class WebDavAuthentication
{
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
                "WebDAV Basic credentials cannot contain colons in the username or line breaks.");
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

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Bearer(
        Func<CancellationToken, ValueTask<string>> accessToken)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        return async (
            request,
            cancellationToken) =>
        {
            var token = await accessToken(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("The WebDAV bearer token provider returned an empty token.");
            }

            request.Headers.Authorization = new AuthenticationHeaderValue(nameof(Bearer), token);
        };
    }
}

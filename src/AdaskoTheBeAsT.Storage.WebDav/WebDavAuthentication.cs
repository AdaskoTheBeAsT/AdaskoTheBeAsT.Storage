using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.WebDav;

/// <summary>Common authentication callbacks for <see cref="WebDavStorageOptions.AuthenticateAsync"/>.</summary>
public static class WebDavAuthentication
{
    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Basic(
        string username,
        string password) =>
        HttpStorageAuthentication.Basic(username, password, "WebDAV");

    public static Func<HttpRequestMessage, CancellationToken, ValueTask> Bearer(
        Func<CancellationToken, ValueTask<string>> accessToken) =>
        HttpStorageAuthentication.Bearer(
            accessToken,
            "The WebDAV bearer token provider returned an empty token.",
            nameof(accessToken));
}

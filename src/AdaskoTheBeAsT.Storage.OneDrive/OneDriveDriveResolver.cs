using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Azure.Core;

namespace AdaskoTheBeAsT.Storage.OneDrive;

/// <summary>Resolves a OneDrive target (<c>/me/drive</c> or <c>/users/{user}/drive</c>) to its concrete Microsoft Graph drive ID.</summary>
public sealed class OneDriveDriveResolver
{
#pragma warning disable S1075 // Official Microsoft Graph v1.0 endpoint.
    private const string GraphRoot = "https://graph.microsoft.com/v1.0/";
#pragma warning restore S1075

    private readonly OAuthStorageTransport _transport;

    public OneDriveDriveResolver(
        HttpClient client,
        Func<CancellationToken, ValueTask<string>> accessToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(accessToken);
        _transport = new OAuthStorageTransport(client, accessToken);
    }

    public OneDriveDriveResolver(
        HttpClient client,
        TokenCredential credential)
        : this(client, OneDriveStorage.ToAccessTokenCallback(credential))
    {
    }

    public Task<string> ResolveMeDriveIdAsync(CancellationToken cancellationToken = default) =>
        ResolveAsync(OneDriveDriveTarget.Me(), cancellationToken);

    public Task<string> ResolveUserDriveIdAsync(
        string userIdOrUpn,
        CancellationToken cancellationToken = default) =>
        ResolveAsync(OneDriveDriveTarget.User(userIdOrUpn), cancellationToken);

    private async Task<string> ResolveAsync(
        OneDriveDriveTarget target,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{GraphRoot}{target.GraphDriveRoot}?$select=id");
        using var response = await _transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
        using var json = await OAuthStorageTransport.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return OAuthStorageTransport.RequireString(json.RootElement, "id");
    }
}

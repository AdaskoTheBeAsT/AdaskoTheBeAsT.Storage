using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;

namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Resolves a SharePoint site URL and document library name to a Microsoft Graph drive ID.</summary>
public sealed class SharePointDocumentLibraryResolver
{
    private readonly GraphTransport _graph;

    public SharePointDocumentLibraryResolver(
        TokenCredential credential,
        HttpClient? httpClient = null)
    {
        _graph = new GraphTransport(credential, httpClient);
    }

    public async Task<string> ResolveDriveIdAsync(
        Uri siteUrl,
        string libraryName,
        CancellationToken cancellationToken = default)
    {
        ValidateSiteUrl(siteUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryName);
        cancellationToken.ThrowIfCancellationRequested();

        var siteId = await ResolveSiteIdAsync(siteUrl, cancellationToken).ConfigureAwait(false);
        return await FindDriveIdAsync(siteId, libraryName, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateSiteUrl(Uri siteUrl)
    {
        ArgumentNullException.ThrowIfNull(siteUrl);
        if (!siteUrl.IsAbsoluteUri
            || !string.Equals(siteUrl.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || siteUrl.HostNameType != UriHostNameType.Dns
            || !siteUrl.IsDefaultPort
            || siteUrl.UserInfo.Length != 0
            || siteUrl.Query.Length != 0
            || siteUrl.Fragment.Length != 0)
        {
            throw new ArgumentException(
                "Expected an absolute HTTPS site URL without credentials, a custom port, query, or fragment.",
                nameof(siteUrl));
        }
    }

    private static string RequireId(
        string? id,
        string resource) =>
        string.IsNullOrWhiteSpace(id)
            ? throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture, $"Microsoft Graph did not return a {resource} ID."))
            : id;

    private async Task<string> ResolveSiteIdAsync(
        Uri siteUrl,
        CancellationToken cancellationToken)
    {
        var path = siteUrl.AbsolutePath.Trim('/');
        var sitePath = path.Length == 0
            ? string.Empty
            : string.Join(
                '/',
                path.Split('/')
                    .Select(static segment =>
                        GraphTransport.EscapeSegment(Uri.UnescapeDataString(segment), nameof(siteUrl))));
        var siteTarget = $"sites/{GraphTransport.EscapeSegment(siteUrl.IdnHost, nameof(siteUrl))}:/{sitePath}";

        using var response = await _graph
            .SendGraphAsync(HttpMethod.Get, siteTarget, content: null, ifMatch: null, cancellationToken)
            .ConfigureAwait(false);
        var site = await GraphTransport.ReadJsonAsync<Site>(response, cancellationToken).ConfigureAwait(false);
        return RequireId(site.Id, nameof(site));
    }

    private async Task<string> FindDriveIdAsync(
        string siteId,
        string libraryName,
        CancellationToken cancellationToken)
    {
        var next = new Uri(
            GraphTransport.Endpoint,
            $"sites/{GraphTransport.EscapeSegment(siteId, nameof(siteId))}/drives?$select=id,name");
        while (true)
        {
            DrivePage page;
            using (var response = await _graph.SendGraphAsync(
                           HttpMethod.Get,
                           next.AbsoluteUri,
                           content: null,
                           ifMatch: null,
                           cancellationToken)
                       .ConfigureAwait(false))
            {
                page = await GraphTransport.ReadJsonAsync<DrivePage>(response, cancellationToken).ConfigureAwait(false);
            }

            if (page.Drives is null)
            {
                throw new InvalidDataException("Microsoft Graph returned a page without drives.");
            }

            foreach (var drive in page.Drives)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(drive.Name, libraryName, StringComparison.OrdinalIgnoreCase))
                {
                    return RequireId(drive.Id, nameof(drive));
                }
            }

            if (page.NextLink is null)
            {
                throw new KeyNotFoundException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"No document library named '{libraryName}' was found on the site."));
            }

            next = new Uri(page.NextLink, UriKind.Absolute);
        }
    }

    private sealed record Site([property: JsonPropertyName("id")] string? Id);

    private sealed record Drive(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name);

    private sealed record DrivePage(
        [property: JsonPropertyName("value")] Drive[]? Drives,
        [property: JsonPropertyName("@odata.nextLink")]
        string? NextLink);
}

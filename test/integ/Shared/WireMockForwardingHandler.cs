using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.IntegrationTest.Shared;

/// <summary>
/// Forwards outbound HTTPS requests over real loopback TCP to a local WireMock.Net server while
/// preserving the original path, query string, headers, body, and upstream host in <c>X-Original-Host</c>.
/// This lets SaaS storage adapters run their production HTTPS/host checks unmodified over real HTTP sockets.
/// </summary>
internal sealed class WireMockForwardingHandler(Uri wireMockBaseUri)
    : DelegatingHandler(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
        })
{
    public const string OriginalHostHeader = "X-Original-Host";

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.RequestUri is { IsAbsoluteUri: true } original)
        {
            request.Headers.Remove(OriginalHostHeader);
            request.Headers.TryAddWithoutValidation(OriginalHostHeader, original.Authority);

            var rewritten = new UriBuilder(original)
            {
                Scheme = wireMockBaseUri.Scheme,
                Host = wireMockBaseUri.Host,
                Port = wireMockBaseUri.Port,
            };
            request.RequestUri = rewritten.Uri;
        }

        return base.SendAsync(request, cancellationToken);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.Storage.SharePoint.Test;

public sealed class SharePointStorageTests
{
    private const int FragmentSize = 16 * 320 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UploadSessionStreamsFragmentsWithoutAuthLeakReportsProgressAndDeletesAsync()
    {
        var calls = new List<string>();
        using var handler = new Transport(async (
            request,
            ct) =>
        {
            calls.Add($"{request.Method.Method} {request.RequestUri!.Host}{request.RequestUri.AbsolutePath}");

            if (request.Method == HttpMethod.Post)
            {
                request.Headers.Authorization!.Parameter.Should().Be("sp-token");
                var body = await request.Content!.ReadAsStringAsync(ct);
                body.Should().Contain("\"fail\"");
                return Reply(HttpStatusCode.OK, """{"uploadUrl":"https://contoso.sharepoint.com/upload/sess-1"}""");
            }

            if (request.Method == HttpMethod.Put)
            {
                request.Headers.Authorization.Should().BeNull();
                var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                var range = request.Content.Headers.ContentRange!;
                if (range.To < range.Length - 1)
                {
                    bytes.Should().HaveCount(FragmentSize);
                    return Reply(
                        HttpStatusCode.Accepted,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{{\"nextExpectedRanges\":[\"{FragmentSize}-\"]}}"));
                }

                return Reply(HttpStatusCode.Created, """{"id":"sp-item-1","name":"big.bin","eTag":"\"sp-etag-1\""}""");
            }

            if (request.Method == HttpMethod.Delete)
            {
                request.Headers.Authorization!.Parameter.Should().Be("sp-token");
                request.Headers.IfMatch.ToString().Should().Be("\"sp-etag-1\"");
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var client = new SharePointStorageClient(new StaticCredential("sp-token"), "drive-1", http);
        var storage = new SharePointStorage(
            client,
            new SharePointStorageOptions
            {
                Folder = "validated",
            });

        var payload = new byte[FragmentSize + 7];
        await using var source = new MemoryStream(payload);
        var progress = new RecordingProgress();

        var receipt = await storage.WriteAsync(
            new StorageWriteRequest("reports/big.bin", "application/octet-stream", payload.Length),
            source,
            progress,
            Token);
        await storage.DeleteAsync(receipt, Token);

        receipt.Should().Be(new StorageWriteReceipt("sp-item-1", "\"sp-etag-1\""));
        progress.Counts.Should().Equal(FragmentSize, payload.Length);
        calls.Should()
            .Equal(
                "POST graph.microsoft.com/v1.0/drives/drive-1/root:/validated/reports/big.bin:/createUploadSession",
                "PUT contoso.sharepoint.com/upload/sess-1",
                "PUT contoso.sharepoint.com/upload/sess-1",
                "DELETE graph.microsoft.com/v1.0/drives/drive-1/items/sp-item-1");
    }

    [Fact]
    public async Task StreamingDownloadFollowsRedirectGetsMetadataSupportsRangesAndMapsErrorsAsync()
    {
        var payload = "sharepoint-streaming-download-bytes"u8.ToArray();
        using var handler = new Transport((
            request,
            _) =>
        {
            if (string.Equals(request.RequestUri!.Host, "graph.microsoft.com", StringComparison.Ordinal))
            {
                request.Headers.Authorization!.Parameter.Should().Be("sp-token");
                if (request.RequestUri.AbsolutePath.Contains("missing", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                if (!request.RequestUri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        Reply(
                            HttpStatusCode.OK,
                            """{"id":"item-1","name":"doc.txt","size":35,"eTag":"\"sp-v1\"","file":{"mimeType":"text/plain"}}"""));
                }

                if (request.Headers.TryGetValues("If-Match", out var ifMatch)
                    && !string.Equals(ifMatch.Single(), "\"sp-v1\"", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
                }

                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://contoso.sharepoint.com/preauth/item-1");
                redirect.Headers.ETag = new EntityTagHeaderValue("\"sp-v1\"");
                return Task.FromResult(redirect);
            }

            request.Headers.Authorization.Should().BeNull();
            if (request.Headers.Range is { } range)
            {
                var item = range.Ranges.Single();
                var from = (int)item.From!.Value;
                var to = (int)(item.To ?? payload.Length - 1);
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[from..(to + 1)]),
                };
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
                return Task.FromResult(partial);
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            ok.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            return Task.FromResult(ok);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var client = new SharePointStorageClient(new StaticCredential("sp-token"), "drive-1", http);
        var storage = new SharePointStorage(client);

        var metadata = await storage.GetMetadataAsync("item-1", Token);
        metadata.StoreName.Should().Be("sharepoint");
        metadata.Length.Should().Be(35);
        metadata.ContentType.Should().Be("text/plain");
        metadata.Version.Should().Be("\"sp-v1\"");

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest("item-1"), Token))
        {
            full.Length.Should().Be(payload.Length);
            full.Version.Should().Be("\"sp-v1\"");
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var partial = await storage.OpenReadAsync(
                         new StorageReadRequest("item-1", new StorageByteRange(0, 9), "\"sp-v1\""),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 9, payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload[..10]);
        }

        Func<Task> missingAct = async () =>
        {
            await using var _ = await storage.OpenReadAsync(new StorageReadRequest("missing"), Token);
        };
        (await missingAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        Func<Task> staleAct = async () =>
        {
            await using var _ = await storage.OpenReadAsync(
                new StorageReadRequest("item-1", IfMatch: "\"wrong\""),
                Token);
        };
        (await staleAct.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);
    }

    [Fact]
    public async Task DocumentLibraryResolverResolvesAcrossPagedDrivesAsync()
    {
        using var handler = new Transport((
            request,
            _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(
                    "/sites/contoso.sharepoint.com:/sites/eng",
                    StringComparison.Ordinal))
            {
                return Task.FromResult(Reply(HttpStatusCode.OK, """{"id":"site-1"}"""));
            }

            if (request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal))
            {
                return Task.FromResult(
                    Reply(HttpStatusCode.OK, """{"value":[{"id":"drive-docs","name":"Documents"}]}"""));
            }

            return Task.FromResult(
                Reply(
                    HttpStatusCode.OK,
                    """{"value":[{"id":"drive-other","name":"Assets"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/sites/site-1/drives?page=2"}"""));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var resolver = new SharePointDocumentLibraryResolver(new StaticCredential("tok"), http);
        var driveId = await resolver.ResolveDriveIdAsync(
            new Uri("https://contoso.sharepoint.com/sites/eng"),
            "Documents",
            Token);
        driveId.Should().Be("drive-docs");
    }

    [Fact]
    public async Task DocumentLibraryResolverShouldRejectContinuationOutsideGraphAsync()
    {
        var calls = 0;
        using var handler = new Transport((
            request,
            _) =>
        {
            request.RequestUri!.Host.Should().Be("graph.microsoft.com");
            return Task.FromResult(
                ++calls == 1
                    ? Reply(HttpStatusCode.OK, """{"id":"site-1"}""")
                    : Reply(
                        HttpStatusCode.OK,
                        """{"value":[],"@odata.nextLink":"https://other.example.test/drives"}"""));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var resolver = new SharePointDocumentLibraryResolver(new StaticCredential("tok"), http);
        Func<Task<string>> act = async () => await resolver
            .ResolveDriveIdAsync(
                new Uri("https://contoso.sharepoint.com/sites/Team"),
                "Reports",
                Token)
            .ConfigureAwait(true);

        await act.Should().ThrowAsync<InvalidDataException>();
        calls.Should().Be(2);
    }

    [Theory]
    [InlineData("sites/Team")]
    [InlineData("http://contoso.sharepoint.com/sites/Team")]
    [InlineData("https://contoso.sharepoint.com/sites/Team?view=all")]
    [InlineData("https://contoso.sharepoint.com/sites/Team#fragment")]
    public async Task DocumentLibraryResolverShouldRejectInvalidSiteUrlWithoutContactingGraphAsync(string siteUrl)
    {
        using var handler = new Transport((
            _,
            _) => throw new InvalidOperationException("Unexpected request."));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014
        var resolver = new SharePointDocumentLibraryResolver(new StaticCredential("tok"), http);

        Func<Task<string>> act = async () => await resolver
            .ResolveDriveIdAsync(
                new Uri(siteUrl, UriKind.RelativeOrAbsolute),
                "Reports",
                Token)
            .ConfigureAwait(true);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task CustomClientRejectsRangesVerifiesIfMatchAndRegistersViaDependencyInjectionAsync()
    {
        await using var downloadStream = new MemoryStream("hello"u8.ToArray());
        var mockClient = new Mock<ISharePointStorageClient>(MockBehavior.Strict);
        mockClient.Setup(c => c.GetItemAsync("item-9", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new SharePointItem
                {
                    Id = "item-9",
                    ETag = "\"etag-9\"",
                });
        mockClient.Setup(c => c.OpenDownloadAsync("item-9", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SharePointDownload(downloadStream, "text/plain", 5));

        var services = new ServiceCollection();
        services.AddStorageSharePoint(mockClient.Object);
        services.AddStorageSharePoint(_ => mockClient.Object, options => options.StoreName = "sp-archive");

        await using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        var read = resolver.ResolveRead(SharePointStorageOptions.DefaultStoreName);
        read.Should().BeOfType<SharePointStorage>();
        read.ProviderName.Should().Be(nameof(SharePoint));
        resolver.ResolveWrite("sp-archive").Should().BeOfType<SharePointStorage>();

        Func<Task> rangeAct = async () =>
        {
            await using var _ = await read.OpenReadAsync(
                new StorageReadRequest("item-9", new StorageByteRange(0, 2)),
                Token);
        };
        (await rangeAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.UnsupportedRange);

        await using var ok = await read.OpenReadAsync(new StorageReadRequest("item-9", IfMatch: "\"etag-9\""), Token);
        ok.Length.Should().Be(5);
        ok.Version.Should().Be("\"etag-9\"");
    }

    private static HttpResponseMessage Reply(
        HttpStatusCode status,
        string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class StaticCredential(string token) : TokenCredential
    {
        public override AccessToken GetToken(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) =>
            new(token, DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AccessToken(token, DateTimeOffset.UtcNow.AddHours(1)));
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send?.Invoke(request, cancellationToken)
            ?? throw new InvalidOperationException("No send delegate configured.");
    }

    private sealed class RecordingProgress : IProgress<long>
    {
        public List<long> Counts { get; } = [];

        public void Report(long value) => Counts.Add(value);
    }
}

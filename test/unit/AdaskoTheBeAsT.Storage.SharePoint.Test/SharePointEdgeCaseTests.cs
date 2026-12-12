using System;
using System.Collections.Generic;
using System.IO;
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

public sealed class SharePointEdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ServiceCollectionNullFactoryItemIdValidationAndCustomClientEdgeCasesWorkAsync()
    {
        var nullServices = new ServiceCollection();
        nullServices.AddStorageSharePoint(_ => null!);
        await using (var sp = nullServices.BuildServiceProvider())
        {
            var act = () => sp.GetRequiredService<IStorageStoreResolver>();
            act.Should().Throw<InvalidOperationException>();
        }

        var mockClient = new Mock<ISharePointStorageClient>(MockBehavior.Strict);
        var storage = new SharePointStorage(mockClient.Object);

        // Nested item ID with '/' rejected
        Func<Task> badMetaKey = async () => await storage.GetMetadataAsync("folder/item-1", Token);
        (await badMetaKey.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        Func<Task> badDeleteKey =
            async () => await storage.DeleteAsync(new StorageWriteReceipt("folder/item-1"), Token);
        (await badDeleteKey.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        // Delete swallows 404 and maps 500 to Unavailable
        mockClient.Setup(c => c.DeleteAsync("gone", ifMatch: null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("missing", inner: null, HttpStatusCode.NotFound));
        await storage.DeleteAsync(new StorageWriteReceipt("gone"), Token);

        mockClient.Setup(c => c.DeleteAsync("boom", ifMatch: null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("err", inner: null, HttpStatusCode.InternalServerError));
        Func<Task> deleteBoom = async () => await storage.DeleteAsync(new StorageWriteReceipt("boom"), Token);
        (await deleteBoom.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);

        // Write without progress + empty returned item ID throws InvalidDataException
        mockClient.Setup(c => c.UploadAsync(
                "empty-id.txt",
                It.IsAny<Stream>(),
                3,
                SharePointConflictBehavior.Replace,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SharePointItem());
        await using var src = new MemoryStream("abc"u8.ToArray());
        Func<Task> emptyIdWrite = async () => await storage.WriteAsync(
            new StorageWriteRequest("empty-id.txt", "text/plain", 3, Overwrite: true),
            src,
            Token);
        await emptyIdWrite.Should().ThrowAsync<InvalidDataException>();

        // Custom client IfMatch wildcard skips GetItemAsync; mismatched ETag fails
        await using var wildcardStream = new MemoryStream("ok"u8.ToArray());
        mockClient.Setup(c => c.OpenDownloadAsync("item-w", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SharePointDownload(wildcardStream, "text/plain", 2));
        await using (var res = await storage.OpenReadAsync(new StorageReadRequest("item-w", IfMatch: "*"), Token))
        {
            res.Length.Should().Be(2);
            res.Version.Should().BeNull();
        }

        mockClient.Setup(c => c.GetItemAsync("item-stale", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new SharePointItem
                {
                    Id = "item-stale",
                    ETag = "\"v2\"",
                });
        Func<Task> staleRead = async () =>
        {
            await using var _ = await storage.OpenReadAsync(
                new StorageReadRequest("item-stale", IfMatch: "v1"),
                Token);
        };
        (await staleRead.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, StorageError.NotFound)]
    [InlineData(HttpStatusCode.Conflict, StorageError.AlreadyExists)]
    [InlineData(HttpStatusCode.PreconditionFailed, StorageError.PreconditionFailed)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, StorageError.RangeNotSatisfiable)]
    [InlineData(HttpStatusCode.Unauthorized, StorageError.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, StorageError.Unauthorized)]
    [InlineData(HttpStatusCode.BadGateway, StorageError.Unavailable)]
    [InlineData(HttpStatusCode.BadRequest, StorageError.IoFailure)]
    public async Task MapHttpExceptionCoversAllStatusCodesAsync(
        HttpStatusCode statusCode,
        StorageError expectedError)
    {
        var mockClient = new Mock<ISharePointStorageClient>(MockBehavior.Strict);
        mockClient.Setup(c => c.GetItemAsync("item-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("http failed", inner: null, statusCode));

        var storage = new SharePointStorage(mockClient.Object);
        Func<Task> act = async () => await storage.GetMetadataAsync("item-1", Token);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(expectedError);
    }

    [Fact]
    public void SharePointDownloadSyncDisposeWithoutResponseWorks()
    {
        using var stream = new MemoryStream("a"u8.ToArray());
        using var directSync = new SharePointDownload(stream, "text/plain", 1);
        directSync.ContentLength.Should().Be(1);
        directSync.ContentType.Should().Be("text/plain");
    }

    [Fact]
    public async Task SharePointDownloadSimpleUploadListDownloadToAndResolverEdgeCasesWorkAsync()
    {
        await using var directStream = new MemoryStream("ab"u8.ToArray());
        await using (var directAsync = new SharePointDownload(directStream, "text/plain", 2))
        {
            directAsync.ContentLength.Should().Be(2);
        }

        // Client: simple Replace upload, ListAsync paging, and DownloadToAsync with redirect
        using var handler = new StubHandler(async (
            request,
            ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put
                && path.EndsWith("/content", StringComparison.Ordinal))
            {
                _ = await request.Content!.ReadAsByteArrayAsync(ct);
                return Reply(HttpStatusCode.OK, """{"id":"simple-1","eTag":"\"e1\""}""");
            }

            if (request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal))
            {
                return Reply(HttpStatusCode.OK, """{"value":[{"id":"c2","name":"b.txt"}]}""");
            }

            if (path.EndsWith("/children", StringComparison.Ordinal))
            {
                return Reply(
                    HttpStatusCode.OK,
                    """{"value":[{"id":"c1","name":"a.txt"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/drives/d1/items/root/children?page=2"}""");
            }

            if (path.EndsWith("/content", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://contoso.sharepoint.com/preauth/file");
                return redirect;
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("downloaded-bytes"u8.ToArray()),
            };
            ok.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return ok;
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var client = new SharePointStorageClient(new StaticCredential("tok"), "d1", http);

        await using var uploadData = new MemoryStream("hello"u8.ToArray());
        var uploaded = await client.UploadAsync(
            "docs/simple.txt",
            uploadData,
            uploadData.Length,
            SharePointConflictBehavior.Replace,
            Token);
        uploaded.Id.Should().Be("simple-1");

        var items = new List<SharePointItem>();
        await foreach (var item in client.ListAsync(cancellationToken: Token))
        {
            items.Add(item);
        }

        items.Should().HaveCount(2);

        await using var dest = new MemoryStream();
        await client.DownloadToAsync("simple-1", dest, Token);
        dest.ToArray().Should().Equal("downloaded-bytes"u8.ToArray());

        await using (var dlAsync = await client.OpenDownloadAsync("simple-1", Token))
        {
            dlAsync.ContentType.Should().Be("application/octet-stream");
            dlAsync.ContentLength.Should().Be(16);
        }

        // Rejects default Authorization header on HttpClient
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "bad");
        Func<Task> dirtyHeaderAct = async () => await client.GetItemAsync("simple-1", Token);
        await dirtyHeaderAct.Should().ThrowAsync<InvalidOperationException>();

        // Rejects invalid driveId segment
        Action badDrive = () => _ = new SharePointStorageClient(new StaticCredential("tok"), "bad/drive", http);
        badDrive.Should().Throw<ArgumentException>();

        // Resolver: root site URL and library not found
        using var resolverHandler = new StubHandler((
            request,
            _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/drives", StringComparison.Ordinal))
            {
                return Task.FromResult(Reply(HttpStatusCode.OK, """{"value":[{"id":"d1","name":"Other"}]}"""));
            }

            return Task.FromResult(Reply(HttpStatusCode.OK, """{"id":"root-site"}"""));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var resolverHttp = new HttpClient(resolverHandler);
#pragma warning restore IDISP014
        var resolver = new SharePointDocumentLibraryResolver(new StaticCredential("tok"), resolverHttp);
        Func<Task> missingLib = async () => await resolver.ResolveDriveIdAsync(
            new Uri("https://contoso.sharepoint.com/"),
            "Documents",
            Token);
        await missingLib.Should().ThrowAsync<KeyNotFoundException>();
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

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send?.Invoke(request, cancellationToken)
            ?? throw new InvalidOperationException("No send delegate configured.");
    }
}

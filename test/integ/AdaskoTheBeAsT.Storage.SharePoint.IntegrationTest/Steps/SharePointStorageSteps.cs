using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AdaskoTheBeAsT.Storage.IntegrationTest.Shared;
using AwesomeAssertions;
using Azure.Core;
using Reqnroll;
using WireMock.Matchers;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;
using Request = WireMock.RequestBuilders.Request;

namespace AdaskoTheBeAsT.Storage.SharePoint.IntegrationTest.Steps;

[Binding]
public sealed class SharePointStorageSteps : IDisposable
{
    private const int FragmentSize = 16 * 320 * 1024; // 5 MiB
    private static readonly byte[] SamplePayload = "sharepoint-wiremock-streaming-bytes"u8.ToArray();

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly List<long> _progress = [];
    private HttpClient? _httpClient;
    private SharePointStorage? _storage;
    private StorageWriteReceipt? _receipt;
    private byte[]? _multiPayload;
    private Exception? _caughtException;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a SharePoint WireMock server configured for full lifecycle")]
    public void GivenWireMockFullLifecycle()
    {
        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/v1.0/drives/drive-1/root:/validated/*:/createUploadSession"))
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "graph.microsoft.com")
                    .WithHeader("Authorization", "Bearer test-graph-token")
                    .UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"uploadUrl":"https://contoso.sharepoint.com/upload-sessions/sess-1"}"""));

        _server.Given(
                Request.Create()
                    .WithPath("/upload-sessions/sess-1")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "contoso.sharepoint.com")
                    .UsingPut())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(201)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{{\"id\":\"item-123\",\"name\":\"pixel.png\",\"size\":{SamplePayload.Length},\"eTag\":\"\\\"etag-v1\\\"\"}}")));

        _server.Given(
                Request.Create()
                    .WithPath("/v1.0/drives/drive-1/items/item-123")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "graph.microsoft.com")
                    .WithHeader("Authorization", "Bearer test-graph-token")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{{\"id\":\"item-123\",\"name\":\"pixel.png\",\"size\":{SamplePayload.Length},\"eTag\":\"\\\"etag-v1\\\"\",\"file\":{{\"mimeType\":\"image/png\"}}}}")));

        _server.Given(
                Request.Create()
                    .WithPath("/v1.0/drives/drive-1/items/item-123/content")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "graph.microsoft.com")
                    .WithHeader("Authorization", "Bearer test-graph-token")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(302)
                    .WithHeader("Location", "https://contoso.sharepoint.com/preauth/item-123")
                    .WithHeader("ETag", "\"etag-v1\""));

        _server.Given(
                Request.Create()
                    .WithPath("/preauth/item-123")
                    .WithHeader("Range", "bytes=0-9")
                    .UsingGet())
            .AtPriority(1)
            .RespondWith(
                Response.Create()
                    .WithStatusCode(206)
                    .WithHeader("Content-Type", "image/png")
                    .WithHeader(
                        "Content-Range",
                        string.Create(CultureInfo.InvariantCulture, $"bytes 0-9/{SamplePayload.Length}"))
                    .WithBody(SamplePayload[..10]));

        _server.Given(
                Request.Create()
                    .WithPath("/preauth/item-123")
                    .UsingGet())
            .AtPriority(2)
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "image/png")
                    .WithBody(SamplePayload));

        _server.Given(
                Request.Create()
                    .WithPath("/v1.0/drives/drive-1/items/item-123")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "graph.microsoft.com")
                    .WithHeader("Authorization", "Bearer test-graph-token")
                    .WithHeader("If-Match", "\"etag-v1\"")
                    .UsingDelete())
            .RespondWith(Response.Create().WithStatusCode(204));

        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(new WireMockForwardingHandler(new Uri(_server.Url!)));
#pragma warning restore IDISP014
        var client = new SharePointStorageClient(new StaticTokenCredential("test-graph-token"), "drive-1", _httpClient);
        _storage = new SharePointStorage(
            client,
            new SharePointStorageOptions
            {
                Folder = "validated",
            });
    }

    [Given("a SharePoint WireMock server configured for multi-fragment 5 MiB upload")]
    public void GivenWireMockMultiFragment()
    {
        _multiPayload = new byte[FragmentSize + 1234];
        Random.Shared.NextBytes(_multiPayload);

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/v1.0/drives/drive-1/root:/multi/*:/createUploadSession"))
                    .UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"uploadUrl":"https://contoso.sharepoint.com/upload-sessions/sess-multi"}"""));

        _server.Given(
                Request.Create()
                    .WithPath("/upload-sessions/sess-multi")
                    .WithHeader(
                        "Content-Range",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"bytes 0-{FragmentSize - 1}/{_multiPayload.Length}"))
                    .UsingPut())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.Accepted)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{{\"nextExpectedRanges\":[\"{FragmentSize}-\"]}}")));

        _server.Given(
                Request.Create()
                    .WithPath("/upload-sessions/sess-multi")
                    .WithHeader(
                        "Content-Range",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"bytes {FragmentSize}-{_multiPayload.Length - 1}/{_multiPayload.Length}"))
                    .UsingPut())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.Created)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{{\"id\":\"item-multi\",\"name\":\"big.bin\",\"size\":{_multiPayload.Length},\"eTag\":\"\\\"etag-m\\\"\"}}")));

        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(new WireMockForwardingHandler(new Uri(_server.Url!)));
#pragma warning restore IDISP014
        var client = new SharePointStorageClient(new StaticTokenCredential("test-graph-token"), "drive-1", _httpClient);
        _storage = new SharePointStorage(
            client,
            new SharePointStorageOptions
            {
                Folder = "multi",
            });
    }

    [Given("a SharePoint WireMock server returning a non-HTTPS upload session URL")]
    public void GivenWireMockInsecureUrl()
    {
        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/v1.0/drives/drive-1/root:/*:/createUploadSession"))
                    .UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"uploadUrl":"http://insecure.example/upload"}"""));

        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(new WireMockForwardingHandler(new Uri(_server.Url!)));
#pragma warning restore IDISP014
        var client = new SharePointStorageClient(new StaticTokenCredential("test-graph-token"), "drive-1", _httpClient);
        _storage = new SharePointStorage(client);
    }

    [When("I write object {string} to SharePoint")]
    public async Task WhenIWriteObjectAsync(string objectKey)
    {
        await using var source = new MemoryStream(SamplePayload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(objectKey, "image/png", SamplePayload.Length),
            source,
            Token);
    }

    [When("I write a 5 MiB plus 1234 byte payload to SharePoint with progress tracking")]
    public async Task WhenIWriteMultiFragmentAsync()
    {
        await using var source = new MemoryStream(_multiPayload!);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest("big.bin", "application/octet-stream", _multiPayload!.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [When("I attempt to write object {string} to SharePoint")]
    public async Task WhenIAttemptToWriteAsync(string objectKey)
    {
        await using var source = new MemoryStream(SamplePayload);
        try
        {
            await _storage!.WriteAsync(
                new StorageWriteRequest(objectKey, "image/png", SamplePayload.Length),
                source,
                Token);
        }
        catch (Exception ex)
        {
            _caughtException = ex;
        }
    }

    [Then("SharePoint confirms receipt {string} with ETag {string} without leaking Authorization")]
    public void ThenConfirmsReceiptWithoutAuthLeak(
        string expectedId,
        string expectedEtag)
    {
        _receipt.Should().Be(new StorageWriteReceipt(expectedId, $"\"{expectedEtag}\""));
        var sessionPut = _server.LogEntries
            .Single(e => string.Equals(e.RequestMessage!.Path, "/upload-sessions/sess-1", StringComparison.Ordinal))
            .RequestMessage!;
        sessionPut.Headers!.Should().NotContainKey("Authorization");
        sessionPut.Headers["Content-Range"]
            .Single()
            .Should()
            .Be(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"bytes 0-{SamplePayload.Length - 1}/{SamplePayload.Length}"));
        sessionPut.BodyAsBytes.Should().Equal(SamplePayload);
    }

    [Then("SharePoint metadata and redirected streaming read return the stored payload for {string}")]
    public async Task ThenMetadataAndReadMatchAsync(string itemId)
    {
        var metadata = await _storage!.GetMetadataAsync(itemId, Token);
        metadata.ObjectKey.Should().Be(itemId);
        metadata.Length.Should().Be(SamplePayload.Length);
        metadata.ContentType.Should().Be("image/png");
        metadata.Version.Should().Be("\"etag-v1\"");

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(itemId), Token))
        {
            full.Version.Should().Be("\"etag-v1\"");
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(SamplePayload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(itemId, new StorageByteRange(0, 9)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 9, SamplePayload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(SamplePayload[..10]);
        }

        var preauthGets = _server.LogEntries
            .Where(e => string.Equals(e.RequestMessage!.Path, "/preauth/item-123", StringComparison.Ordinal))
            .ToList();
        preauthGets.Should().NotBeEmpty();
        preauthGets.Should().OnlyContain(e => !e.RequestMessage!.Headers!.ContainsKey("Authorization"));
    }

    [Then("deleting the SharePoint item sends DELETE with If-Match")]
    public async Task ThenDeletingSendsIfMatchAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        _server.LogEntries.Should()
            .ContainSingle(e =>
                string.Equals(e.RequestMessage!.Method, "DELETE", StringComparison.Ordinal)
                && string.Equals(
                    e.RequestMessage.Path,
                    "/v1.0/drives/drive-1/items/item-123",
                    StringComparison.Ordinal));
    }

    [Then("SharePoint uploads 2 fragments matching the payload and reports cumulative progress")]
    public void ThenMultiFragmentMatches()
    {
        _receipt.Should().Be(new StorageWriteReceipt("item-multi", "\"etag-m\""));
        _progress.Should().Equal(FragmentSize, _multiPayload!.Length);

        var puts = _server.LogEntries
            .Where(e => string.Equals(e.RequestMessage!.Method, "PUT", StringComparison.Ordinal))
            .ToList();
        puts.Should().HaveCount(2);
        var reassembled = puts[0].RequestMessage!.BodyAsBytes!
            .Concat(puts[1].RequestMessage!.BodyAsBytes!)
            .ToArray();
        reassembled.Should().Equal(_multiPayload);
    }

    [Then("SharePoint rejects the insecure URL with InvalidDataException and sends no PUT")]
    public void ThenRejectsInsecureUrl()
    {
        _caughtException.Should().BeOfType<InvalidDataException>();
        _server.LogEntries.Should()
            .ContainSingle(e => string.Equals(e.RequestMessage!.Method, "POST", StringComparison.Ordinal));
        _server.LogEntries.Should()
            .NotContain(e => string.Equals(e.RequestMessage!.Method, "PUT", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
        _server.Dispose();
    }

    private sealed class StaticTokenCredential(string token) : TokenCredential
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

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        public void Report(long value) => onReport?.Invoke(value);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AdaskoTheBeAsT.Storage.IntegrationTest.Shared;
using AwesomeAssertions;
using Azure.Core;
using Reqnroll;
using WireMock.Server;
using Xunit;
using WireMockRequest = WireMock.RequestBuilders.Request;
using WireMockResponse = WireMock.ResponseBuilders.Response;

namespace AdaskoTheBeAsT.Storage.OneDrive.IntegrationTest.Steps;

[Binding]
public sealed class OneDriveStorageSteps : IDisposable
{
    private const int FragmentSize = 16 * 320 * 1024; // 5 MiB
    private static readonly byte[] SamplePayload = "onedrive-wiremock-streaming-bytes"u8.ToArray();

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly List<long> _progress = [];
    private HttpClient? _httpClient;
    private OneDriveStorage? _storage;
    private StorageWriteReceipt? _receipt;
    private byte[]? _multiPayload;
    private bool _fragmentSawAuth;
    private bool _downloadSawAuth;
    private int _deleteCount;
    private int _fragmentCount;
    private string? _seenIfMatch;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a OneDrive WireMock server configured for full lifecycle")]
    public void GivenWireMockFullLifecycle()
    {
        _server.Given(WireMockRequest.Create().UsingGet().WithPath("/v1.0/me/drive"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"id":"b!resolved-me-drive"}"""));

        _server.Given(
                WireMockRequest.Create()
                    .UsingPost()
                    .WithPath("/v1.0/drives/b!resolved-me-drive/root:/Incoming/*:/createUploadSession"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"uploadUrl":"https://api.onedrive.com/rup/session-png"}"""));

        _server.Given(WireMockRequest.Create().UsingPut().WithPath("/rup/session-png"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithCallback(req =>
                    {
                        if (req.Headers?.ContainsKey("Authorization") == true)
                        {
                            _fragmentSawAuth = true;
                        }

                        return new WireMock.ResponseMessage
                        {
                            StatusCode = 201,
                            Headers = new Dictionary<string, WireMock.Types.WireMockList<string>>(
                                StringComparer.Ordinal)
                            {
                                ["Content-Type"] = [with("application/json")],
                            },
                            BodyData = new WireMock.Util.BodyData
                            {
                                DetectedBodyType = WireMock.Types.BodyType.String,
                                BodyAsString = """{"id":"od-item-1","eTag":"\"od-etag-1\""}""",
                            },
                        };
                    }));

        _server.Given(WireMockRequest.Create().UsingGet().WithPath("/v1.0/drives/b!resolved-me-drive/items/od-item-1"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{{\"id\":\"od-item-1\",\"name\":\"pixel.png\",\"size\":{SamplePayload.Length},\"eTag\":\"\\\"od-etag-1\\\"\",\"file\":{{\"mimeType\":\"image/png\"}}}}")));

        _server.Given(
                WireMockRequest.Create()
                    .UsingGet()
                    .WithPath("/v1.0/drives/b!resolved-me-drive/items/od-item-1/content"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(302)
                    .WithHeader("Location", "https://contoso-my.sharepoint.com/preauth/od-item-1")
                    .WithHeader("ETag", "\"od-etag-1\""));

        _server.Given(WireMockRequest.Create().UsingGet().WithPath("/preauth/od-item-1"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithCallback(req =>
                    {
                        if (req.Headers?.ContainsKey("Authorization") == true)
                        {
                            _downloadSawAuth = true;
                        }

                        return new WireMock.ResponseMessage
                        {
                            StatusCode = 200,
                            Headers = new Dictionary<string, WireMock.Types.WireMockList<string>>(
                                StringComparer.Ordinal)
                            {
                                ["Content-Type"] = [with("image/png")],
                            },
                            BodyData = new WireMock.Util.BodyData
                            {
                                DetectedBodyType = WireMock.Types.BodyType.Bytes,
                                BodyAsBytes = SamplePayload,
                            },
                        };
                    }));

        _server.Given(
                WireMockRequest.Create().UsingDelete().WithPath("/v1.0/drives/b!resolved-me-drive/items/od-item-1"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithCallback(req =>
                    {
                        _seenIfMatch = req.Headers?["If-Match"].FirstOrDefault();
                        var count = Interlocked.Increment(ref _deleteCount);
                        return new WireMock.ResponseMessage
                        {
                            StatusCode = count == 1 ? 204 : 404,
                        };
                    }));

        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(new WireMockForwardingHandler(new Uri(_server.Url!)));
#pragma warning restore IDISP014
    }

    [Given("a OneDrive WireMock server configured for multi-fragment 5 MiB upload")]
    public void GivenWireMockMultiFragment()
    {
        _multiPayload = new byte[FragmentSize + 1024];
        Random.Shared.NextBytes(_multiPayload);

        _server.Given(
                WireMockRequest.Create().UsingPost().WithPath("/v1.0/me/drive/root:/multi.bin:/createUploadSession"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"uploadUrl":"https://api.onedrive.com/rup/session-multi"}"""));

        _server.Given(WireMockRequest.Create().UsingPut().WithPath("/rup/session-multi"))
            .RespondWith(
                WireMockResponse.Create()
                    .WithCallback(_ =>
                    {
                        var idx = Interlocked.Increment(ref _fragmentCount);
                        if (idx == 1)
                        {
                            return new WireMock.ResponseMessage
                            {
                                StatusCode = 202,
                            };
                        }

                        return new WireMock.ResponseMessage
                        {
                            StatusCode = 201,
                            Headers = new Dictionary<string, WireMock.Types.WireMockList<string>>(
                                StringComparer.Ordinal)
                            {
                                ["Content-Type"] = [with("application/json")],
                            },
                            BodyData = new WireMock.Util.BodyData
                            {
                                DetectedBodyType = WireMock.Types.BodyType.String,
                                BodyAsString = """{"id":"od-item-multi","eTag":"\"od-m1\""}""",
                            },
                        };
                    }));

        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(new WireMockForwardingHandler(new Uri(_server.Url!)));
#pragma warning restore IDISP014
        _storage = new OneDriveStorage(_httpClient, _ => ValueTask.FromResult("od-tok"));
    }

    [When("I resolve the Me drive and write object {string} to OneDrive")]
    public async Task WhenIResolveAndWriteAsync(string objectKey)
    {
        var credential = new StaticCredential("graph-wire-token");
        var resolver = new OneDriveDriveResolver(_httpClient!, credential);
        var driveId = await resolver.ResolveMeDriveIdAsync(Token);
        driveId.Should().Be("b!resolved-me-drive");

        _storage = new OneDriveStorage(
            _httpClient!,
            credential,
            new OneDriveStorageOptions
            {
                Target = OneDriveDriveTarget.Drive(driveId),
                Folder = "Incoming",
            });

        await using var source = new MemoryStream(SamplePayload);
        _receipt = await _storage.WriteAsync(
            new StorageWriteRequest(objectKey, "image/png", SamplePayload.Length),
            source,
            Token);
    }

    [When("I write a 5 MiB plus 1024 byte payload to OneDrive with progress tracking")]
    public async Task WhenIWriteMultiFragmentAsync()
    {
        await using var source = new MemoryStream(_multiPayload!);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest("multi.bin", "application/octet-stream", _multiPayload!.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [Then("OneDrive confirms receipt {string} without leaking Authorization to the upload URL")]
    public void ThenConfirmsReceiptWithoutAuthLeak(string expectedId)
    {
        _receipt.Should().Be(new StorageWriteReceipt(expectedId, "\"od-etag-1\""));
        _fragmentSawAuth.Should().BeFalse();
    }

    [Then("OneDrive metadata and redirected streaming read return the stored payload for {string}")]
    public async Task ThenMetadataAndReadMatchAsync(string itemId)
    {
        var metadata = await _storage!.GetMetadataAsync(itemId, Token);
        metadata.ObjectKey.Should().Be(itemId);
        metadata.Length.Should().Be(SamplePayload.Length);
        metadata.ContentType.Should().Be("image/png");
        metadata.Version.Should().Be("\"od-etag-1\"");

        await using var read = await _storage.OpenReadAsync(new StorageReadRequest(itemId), Token);
        read.Version.Should().Be("\"od-etag-1\"");
        read.SupportsRange.Should().BeTrue();
        await using var ms = new MemoryStream();
        await read.Content.CopyToAsync(ms, Token);
        ms.ToArray().Should().Equal(SamplePayload);
        _downloadSawAuth.Should().BeFalse();
    }

    [Then("deleting the OneDrive object twice sends If-Match and completes idempotently")]
    public async Task ThenDeletingTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);
        _seenIfMatch.Should().Be("\"od-etag-1\"");
        _deleteCount.Should().Be(2);
    }

    [Then("OneDrive uploads 2 fragments and reports cumulative progress")]
    public void ThenUploadsTwoFragmentsWithProgress()
    {
        _receipt.Should().Be(new StorageWriteReceipt("od-item-multi", "\"od-m1\""));
        _fragmentCount.Should().Be(2);
        _progress.Should().Equal(FragmentSize, _multiPayload!.Length);
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
        _server.Dispose();
    }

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

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        public void Report(long value) => onReport?.Invoke(value);
    }
}

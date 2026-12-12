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
using Microsoft.AspNetCore.Builder;
using Reqnroll;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Settings;
using Xunit;

namespace AdaskoTheBeAsT.Storage.GoogleDrive.IntegrationTest.Steps;

[Binding]
public sealed class GoogleDriveStorageSteps : IDisposable
{
    private const int ChunkSize = 8 * 1024 * 1024;
    private static readonly byte[] SamplePayload = "google-drive-wiremock-streaming-payload"u8.ToArray();

    private readonly List<long> _progress = [];
    private WireMockServer? _server;
    private HttpClient? _httpClient;
    private GoogleDriveStorage? _storage;
    private StorageWriteReceipt? _receipt;
    private byte[]? _multiChunkPayload;
    private Exception? _caughtException;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a Google Drive WireMock server configured for full lifecycle")]
    public void GivenWireMockFullLifecycle()
    {
        _server = WireMockServer.Start();

        _server.Given(
                Request.Create()
                    .WithPath("/drive/v3/files/generateIds")
                    .WithParam("count", "1")
                    .WithParam("space", "drive")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "www.googleapis.com")
                    .WithHeader("Authorization", "Bearer test-drive-token")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"ids":["drive-id-1"]}"""));

        _server.Given(
                Request.Create()
                    .WithPath("/upload/drive/v3/files")
                    .WithParam("uploadType", "resumable")
                    .WithParam("supportsAllDrives", "true")
                    .WithHeader("X-Upload-Content-Type", "image/png")
                    .WithHeader("X-Upload-Content-Length", SamplePayload.Length.ToString(CultureInfo.InvariantCulture))
                    .UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader(
                        "Location",
                        "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=session-1"));

        _server.Given(
                Request.Create()
                    .WithPath("/upload/drive/v3/files")
                    .WithParam("upload_id", "session-1")
                    .UsingPut())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"id":"drive-id-1","version":"1"}"""));

        _server.Given(
                Request.Create()
                    .WithPath("/drive/v3/files/drive-id-1")
                    .WithParam("fields")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{{\"id\":\"drive-id-1\",\"name\":\"images/pixel.png\",\"size\":\"{SamplePayload.Length}\",\"mimeType\":\"image/png\",\"version\":\"1\"}}")));

        _server.Given(
                Request.Create()
                    .WithPath("/drive/v3/files/drive-id-1")
                    .WithParam("alt", "media")
                    .WithHeader("Range", "bytes=0-11")
                    .UsingGet())
            .AtPriority(1)
            .RespondWith(
                Response.Create()
                    .WithStatusCode(206)
                    .WithHeader("Content-Type", "image/png")
                    .WithHeader("ETag", "\"gd-1\"")
                    .WithHeader(
                        "Content-Range",
                        string.Create(CultureInfo.InvariantCulture, $"bytes 0-11/{SamplePayload.Length}"))
                    .WithBody(SamplePayload[..12]));

        _server.Given(
                Request.Create()
                    .WithPath("/drive/v3/files/drive-id-1")
                    .WithParam("alt", "media")
                    .UsingGet())
            .AtPriority(2)
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "image/png")
                    .WithHeader("ETag", "\"gd-1\"")
                    .WithBody(SamplePayload));

        _server.Given(
                Request.Create()
                    .WithPath("/drive/v3/files/drive-id-1")
                    .WithParam("supportsAllDrives", "true")
                    .UsingPatch())
            .InScenario("delete")
            .WillSetStateTo("deleted")
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("{}"));

        _server.Given(
                Request.Create()
                    .WithPath("/drive/v3/files/drive-id-1")
                    .WithParam("supportsAllDrives", "true")
                    .UsingPatch())
            .InScenario("delete")
            .WhenStateIs("deleted")
            .RespondWith(Response.Create().WithStatusCode(404));

        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(new WireMockForwardingHandler(new Uri(_server.Url!)));
#pragma warning restore IDISP014
        _storage = new GoogleDriveStorage(_httpClient, _ => ValueTask.FromResult("test-drive-token"), "folder-99");
    }

    [Given("a Google Drive WireMock server configured for multi-chunk 308 resumable upload")]
    public void GivenWireMockMultiChunk()
    {
        _server = WireMockServer.Start(
            new WireMockServerSettings
            {
                PreWireMockMiddlewareInit = app =>
                {
                    ((IApplicationBuilder)app).Use(async (
                        ctx,
                        next) =>
                    {
                        ctx.Response.OnStarting(() =>
                        {
                            if (ctx.Response.Headers.TryGetValue("X-WireMock-Range", out var value))
                            {
                                ctx.Response.Headers.Remove("X-WireMock-Range");
                                ctx.Response.Headers.Range = value;
                            }

                            return Task.CompletedTask;
                        });
                        if (next is not null)
                        {
                            await next();
                        }
                    });
                },
            });

        _multiChunkPayload = new byte[ChunkSize + 2048];
        Random.Shared.NextBytes(_multiChunkPayload);

        _server.Given(Request.Create().WithPath("/drive/v3/files/generateIds").UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"ids":["drive-multi-1"]}"""));

        _server.Given(Request.Create().WithPath("/upload/drive/v3/files").UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader(
                        "Location",
                        "https://content.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=multi-1"));

        _server.Given(
                Request.Create()
                    .WithPath("/upload/drive/v3/files")
                    .WithParam("upload_id", "multi-1")
                    .WithHeader(
                        "Content-Range",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"bytes 0-{ChunkSize - 1}/{_multiChunkPayload.Length}"))
                    .UsingPut())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(308)
                    .WithHeader(
                        "X-WireMock-Range",
                        string.Create(CultureInfo.InvariantCulture, $"bytes=0-{ChunkSize - 1}")));

        _server.Given(
                Request.Create()
                    .WithPath("/upload/drive/v3/files")
                    .WithParam("upload_id", "multi-1")
                    .WithHeader(
                        "Content-Range",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"bytes {ChunkSize}-{_multiChunkPayload.Length - 1}/{_multiChunkPayload.Length}"))
                    .UsingPut())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"id":"drive-multi-1","version":"1"}"""));

        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(new WireMockForwardingHandler(new Uri(_server.Url!)));
#pragma warning restore IDISP014
        _storage = new GoogleDriveStorage(_httpClient, _ => ValueTask.FromResult("test-drive-token"), "folder-99");
    }

    [Given("a Google Drive WireMock server returning an untrusted upload Location host")]
    public void GivenWireMockUntrustedLocation()
    {
        _server = WireMockServer.Start();

        _server.Given(Request.Create().WithPath("/drive/v3/files/generateIds").UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"ids":["drive-bad-1"]}"""));

        _server.Given(Request.Create().WithPath("/upload/drive/v3/files").UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Location", "https://evil.example/upload/steal"));

        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(new WireMockForwardingHandler(new Uri(_server.Url!)));
#pragma warning restore IDISP014
        _storage = new GoogleDriveStorage(_httpClient, _ => ValueTask.FromResult("test-drive-token"), "folder-99");
    }

    [When("I write object {string} with content type {string} to Google Drive")]
    public async Task WhenIWriteObjectAsync(
        string objectKey,
        string contentType)
    {
        await using var source = new MemoryStream(SamplePayload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(objectKey, contentType, SamplePayload.Length),
            source,
            Token);
    }

    [When("I write an 8 MiB plus 2048 byte payload to Google Drive with progress tracking")]
    public async Task WhenIWriteMultiChunkAsync()
    {
        await using var source = new MemoryStream(_multiChunkPayload!);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest("big.bin", "application/octet-stream", _multiChunkPayload!.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [When("I attempt to write object {string} to Google Drive")]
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

    [Then("Google Drive confirms the write receipt with ID {string} and version {string}")]
    public void ThenConfirmsReceipt(
        string id,
        string version)
    {
        _receipt.Should().Be(new StorageWriteReceipt(id, version));
        var putReq = _server!.LogEntries
            .Single(e => string.Equals(e.RequestMessage!.Method, "PUT", StringComparison.Ordinal))
            .RequestMessage!;
        putReq.Headers!["Content-Range"]
            .Single()
            .Should()
            .Be(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"bytes 0-{SamplePayload.Length - 1}/{SamplePayload.Length}"));
        putReq.BodyAsBytes.Should().Equal(SamplePayload);
    }

    [Then("Google Drive metadata and streaming read return the stored content for {string}")]
    public async Task ThenMetadataAndReadMatchAsync(string fileId)
    {
        var metadata = await _storage!.GetMetadataAsync(fileId, Token);
        metadata.ObjectKey.Should().Be(fileId);
        metadata.Length.Should().Be(SamplePayload.Length);
        metadata.ContentType.Should().Be("image/png");
        metadata.Version.Should().Be("1");

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(fileId), Token))
        {
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(SamplePayload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(fileId, new StorageByteRange(0, 11)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 11, SamplePayload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(SamplePayload[..12]);
        }
    }

    [Then("deleting the Google Drive object twice trashes idempotently")]
    public async Task ThenDeletingTwiceTrashesIdempotentlyAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        var patches = _server!.LogEntries
            .Where(e => string.Equals(e.RequestMessage!.Method, "PATCH", StringComparison.Ordinal))
            .ToList();
        patches.Should().HaveCount(2);
        patches[0].RequestMessage!.Body.Should().Contain("\"trashed\":true");
    }

    [Then("Google Drive uploads 2 chunks matching the original payload and reports cumulative progress")]
    public void ThenMultiChunkMatches()
    {
        _receipt.Should().NotBeNull();
        _receipt.Id.Should().Be("drive-multi-1");
        _progress.Should().Equal(ChunkSize, _multiChunkPayload!.Length);

        var puts = _server!.LogEntries
            .Where(e => string.Equals(e.RequestMessage!.Method, "PUT", StringComparison.Ordinal))
            .ToList();
        puts.Should().HaveCount(2);
        var reassembled = puts[0].RequestMessage!.BodyAsBytes!
            .Concat(puts[1].RequestMessage!.BodyAsBytes!)
            .ToArray();
        reassembled.Should().Equal(_multiChunkPayload);
    }

    [Then("Google Drive rejects the untrusted Location with InvalidDataException and sends no PUT")]
    public void ThenRejectsUntrustedLocation()
    {
        _caughtException.Should().BeOfType<InvalidDataException>();
        _server!.LogEntries.Should()
            .NotContain(e => string.Equals(e.RequestMessage!.Method, "PUT", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
        _server?.Dispose();
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        public void Report(long value) => onReport?.Invoke(value);
    }
}

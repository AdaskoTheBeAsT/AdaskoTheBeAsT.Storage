using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AdaskoTheBeAsT.Storage.IntegrationTest.Shared;
using AwesomeAssertions;
using Reqnroll;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Dropbox.IntegrationTest;

[Binding]
public sealed class DropboxStorageSteps : IDisposable
{
    private const int ChunkSize = 8 * 1024 * 1024;

    private static readonly byte[] SamplePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private WireMockServer? _server;
    private WireMockForwardingHandler? _handler;
    private HttpClient? _httpClient;
    private DropboxStorage? _storage;
    private byte[] _payload = [];
    private StorageWriteReceipt? _receipt;
    private List<long> _progress = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a Dropbox WireMock server for single-chunk upload download and delete")]
    public void GivenSingleChunkServer()
    {
        _server = WireMockServer.Start();
        _payload = SamplePng;

        _server.Given(
                Request.Create()
                    .WithPath("/2/files/upload_session/start")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "content.dropboxapi.com")
                    .WithHeader("Authorization", "Bearer test-dbx-token")
                    .UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"session_id":"sess-42"}"""));

        _server.Given(
                Request.Create()
                    .WithPath("/2/files/upload_session/finish")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "content.dropboxapi.com")
                    .WithHeader("Authorization", "Bearer test-dbx-token")
                    .UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"id":"id:abc123","rev":"015f00001"}"""));

        const string metadataJson =
            """{"name":"pixel.png","id":"id:abc123","rev":"015f00001","size":70,"server_modified":"2026-04-01T12:00:00Z"}""";

        _server.Given(
                Request.Create()
                    .WithPath("/2/files/get_metadata")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "api.dropboxapi.com")
                    .WithHeader("Authorization", "Bearer test-dbx-token")
                    .UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(metadataJson));

        _server.Given(
                Request.Create()
                    .WithPath("/2/files/download")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "content.dropboxapi.com")
                    .WithHeader("Authorization", "Bearer test-dbx-token")
                    .WithHeader("Range", "bytes=0-7")
                    .UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(206)
                    .WithHeader("Dropbox-API-Result", metadataJson)
                    .WithHeader("Content-Range", $"bytes 0-7/{_payload.Length}")
                    .WithBody(_payload[..8]));

        _server.Given(
                Request.Create()
                    .WithPath("/2/files/download")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "content.dropboxapi.com")
                    .WithHeader("Authorization", "Bearer test-dbx-token")
                    .UsingPost())
            .AtPriority(10)
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Dropbox-API-Result", metadataJson)
                    .WithBody(_payload));

        _server.Given(
                Request.Create()
                    .WithPath("/2/files/delete_v2")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "api.dropboxapi.com")
                    .WithHeader("Authorization", "Bearer test-dbx-token")
                    .UsingPost())
            .InScenario("delete")
            .WillSetStateTo("deleted")
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("{}"));

        _server.Given(
                Request.Create()
                    .WithPath("/2/files/delete_v2")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "api.dropboxapi.com")
                    .UsingPost())
            .InScenario("delete")
            .WhenStateIs("deleted")
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.Conflict)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"error":{"path_lookup":{".tag":"not_found"}}}"""));

        InitializeStorage("/validated");
    }

    [Given("a Dropbox WireMock server for multi-chunk upload sessions")]
    public void GivenMultiChunkServer()
    {
        _server = WireMockServer.Start();
        _server.Given(Request.Create().WithPath("/2/files/upload_session/start").UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"session_id":"sess-multi"}"""));

        _server.Given(Request.Create().WithPath("/2/files/upload_session/append_v2").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("null"));

        _server.Given(Request.Create().WithPath("/2/files/upload_session/finish").UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"id":"id:multi99","rev":"015f00099"}"""));

        InitializeStorage("/chunked");
    }

    [When("I write a payload to Dropbox key {string}")]
    public async Task WhenWriteSinglePayloadAsync(string key)
    {
        await using var source = new MemoryStream(_payload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(key, "image/png", _payload.Length),
            source,
            Token);

        var finishReq = _server!.LogEntries
            .Single(e => string.Equals(
                e.RequestMessage!.Path,
                "/2/files/upload_session/finish",
                StringComparison.Ordinal))
            .RequestMessage!;
        finishReq.BodyAsBytes.Should().Equal(_payload);
        using var argJson = JsonDocument.Parse(finishReq.Headers!["Dropbox-API-Arg"].Single());
        argJson.RootElement.GetProperty("cursor").GetProperty("session_id").GetString().Should().Be("sess-42");
        var commit = argJson.RootElement.GetProperty("commit");
        commit.GetProperty("path").GetString().Should().Be($"/validated/{key}");
        commit.GetProperty("mode").GetString().Should().Be("add");
        commit.GetProperty("strict_conflict").GetBoolean().Should().BeTrue();
    }

    [When("I write a multi-chunk payload of {int} bytes to Dropbox key {string}")]
    public async Task WhenWriteMultiChunkPayloadAsync(
        int size,
        string key)
    {
        _payload = new byte[size];
        Random.Shared.NextBytes(_payload);
        _progress = [];

        await using var source = new MemoryStream(_payload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(key, "application/octet-stream", _payload.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [Then("the Dropbox receipt has id {string} and version {string}")]
    public void ThenReceiptMatches(
        string id,
        string version)
    {
        _receipt.Should().NotBeNull();
        _receipt.Id.Should().Be(id);
        _receipt.Version.Should().Be(version);
    }

    [Then("Dropbox metadata and full and partial range reads match the uploaded payload")]
    public async Task ThenMetadataAndReadsMatchAsync()
    {
        var metadata = await _storage!.GetMetadataAsync(_receipt!.Id, Token);
        metadata.Length.Should().Be(_payload.Length);
        metadata.Version.Should().Be("015f00001");

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(_receipt.Id), Token))
        {
            full.Length.Should().Be(_payload.Length);
            full.Version.Should().Be("015f00001");
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(_receipt.Id, new StorageByteRange(0, 7), IfMatch: "015f00001"),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 7, _payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload[..8]);
        }
    }

    [Then("deleting the Dropbox receipt twice is idempotent")]
    public async Task ThenDeletingTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        var deletes = _server!.LogEntries
            .Where(e => string.Equals(e.RequestMessage!.Path, "/2/files/delete_v2", StringComparison.Ordinal))
            .ToList();
        deletes.Should().HaveCount(2);
        deletes[0].RequestMessage!.Body.Should().Contain("\"path\":\"id:abc123\"");
        deletes[0].RequestMessage!.Body.Should().Contain("\"parent_rev\":\"015f00001\"");
    }

    [Then("Dropbox progress reported both chunks and WireMock reassembled the exact payload")]
    public void ThenProgressAndReassemblyMatch()
    {
        _progress.Should().Equal(ChunkSize, _payload.Length);
        var appendReq = _server!.LogEntries
            .Single(e => string.Equals(
                e.RequestMessage!.Path,
                "/2/files/upload_session/append_v2",
                StringComparison.Ordinal))
            .RequestMessage!;
        var finishReq = _server.LogEntries
            .Single(e => string.Equals(
                e.RequestMessage!.Path,
                "/2/files/upload_session/finish",
                StringComparison.Ordinal))
            .RequestMessage!;

        appendReq.BodyAsBytes!.Concat(finishReq.BodyAsBytes!).Should().Equal(_payload);
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
        _handler?.Dispose();
        _server?.Dispose();
    }

    private void InitializeStorage(string folder)
    {
        _httpClient?.Dispose();
        _handler?.Dispose();
        _handler = new WireMockForwardingHandler(new Uri(_server!.Url!));
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(_handler);
#pragma warning restore IDISP014
        _storage = new DropboxStorage(
            _httpClient,
            new DropboxStorageOptions
            {
                Folder = folder,
                AccessTokenProvider = static _ => ValueTask.FromResult("test-dbx-token"),
            });
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        private readonly Action<long> _onReport = onReport;

        public void Report(long value) => _onReport?.Invoke(value);
    }
}

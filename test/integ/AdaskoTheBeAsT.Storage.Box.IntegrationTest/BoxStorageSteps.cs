using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AdaskoTheBeAsT.Storage.IntegrationTest.Shared;
using AwesomeAssertions;
using Reqnroll;
using WireMock;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Types;
using WireMock.Util;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Box.IntegrationTest;

[Binding]
public sealed class BoxStorageSteps : IDisposable
{
    private const int PartSize = 8 * 1024 * 1024;

    private static readonly byte[] SamplePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private WireMockServer? _server;
    private WireMockForwardingHandler? _handler;
    private HttpClient? _httpClient;
    private BoxStorage? _storage;
    private byte[] _payload = [];
    private StorageWriteReceipt? _receipt;
    private List<long> _progress = [];
    private string? _uploadOriginalHost;
    private string? _deleteOriginalHost;
    private string? _deleteIfMatch;
    private int _deleteCount;
    private int _receivedParts;
    private int _commitAttempts;
    private string? _seenCommitDigest;
    private string? _expectedWholeDigest;
    private bool _cdnSawAuthorizationHeader;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a Box WireMock server for direct upload download and delete")]
    public void GivenDirectServer()
    {
        _server = WireMockServer.Start();
        _payload = SamplePng;

        _server.Given(Request.Create().UsingPost().WithPath("/api/2.0/files/content"))
            .RespondWith(
                Response.Create()
                    .WithCallback(req =>
                    {
                        _uploadOriginalHost =
                            req.Headers?[WireMockForwardingHandler.OriginalHostHeader].FirstOrDefault();
                        return JsonMessage(201, """{"total_count":1,"entries":[{"id":"77001","etag":"3"}]}""");
                    }));

        _server.Given(Request.Create().UsingGet().WithPath("/2.0/files/77001"))
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"id":"77001","size":70,"etag":"3","modified_at":"2026-04-01T12:00:00Z"}"""));

        _server.Given(Request.Create().UsingGet().WithPath("/2.0/files/77001/content"))
            .RespondWith(
                Response.Create()
                    .WithStatusCode(302)
                    .WithHeader("Location", "https://dl.boxcloud.com/d/1/preauth-token/download")
                    .WithHeader("ETag", "\"3\""));

        _server.Given(Request.Create().UsingGet().WithPath("/d/1/preauth-token/download"))
            .RespondWith(
                Response.Create()
                    .WithCallback(req =>
                    {
                        if (req.Headers?.ContainsKey("Authorization") == true)
                        {
                            _cdnSawAuthorizationHeader = true;
                        }

                        if (req.Headers is not null
                            && req.Headers.TryGetValue("Range", out var rangeValues))
                        {
                            var rangeHeader = rangeValues.FirstOrDefault();
                            if (string.Equals(rangeHeader, "bytes=0-7", StringComparison.Ordinal))
                            {
                                return new ResponseMessage
                                {
                                    StatusCode = 206,
                                    Headers = new Dictionary<string, WireMockList<string>>(StringComparer.Ordinal)
                                    {
                                        ["Content-Range"] = [with($"bytes 0-7/{_payload.Length}")],
                                        ["Content-Type"] = [with("image/png")],
                                    },
                                    BodyData = new BodyData
                                    {
                                        DetectedBodyType = BodyType.Bytes,
                                        BodyAsBytes = _payload[..8],
                                    },
                                };
                            }
                        }

                        return new ResponseMessage
                        {
                            StatusCode = 200,
                            Headers = new Dictionary<string, WireMockList<string>>(StringComparer.Ordinal)
                            {
                                ["Content-Type"] = [with("image/png")],
                            },
                            BodyData = new BodyData
                            {
                                DetectedBodyType = BodyType.Bytes,
                                BodyAsBytes = _payload,
                            },
                        };
                    }));

        _server.Given(Request.Create().UsingDelete().WithPath("/2.0/files/77001"))
            .RespondWith(
                Response.Create()
                    .WithCallback(req =>
                    {
                        _deleteOriginalHost =
                            req.Headers?[WireMockForwardingHandler.OriginalHostHeader].FirstOrDefault();
                        _deleteIfMatch = req.Headers?["If-Match"].FirstOrDefault();
                        var count = Interlocked.Increment(ref _deleteCount);
                        return new ResponseMessage
                        {
                            StatusCode = count == 1 ? 204 : 404,
                        };
                    }));

        InitializeStorage("100");
    }

    [Given("a Box WireMock server for chunked upload sessions")]
    public void GivenChunkedServer()
    {
        _server = WireMockServer.Start();

        _server.Given(Request.Create().UsingPost().WithPath("/api/2.0/files/upload_sessions"))
            .RespondWith(
                Response.Create()
                    .WithStatusCode(201)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $$$"""
                               {
                                 "id": "box-sess-99",
                                 "part_size": {{{PartSize}}},
                                 "session_endpoints": {
                                   "upload_part": "https://upload.box.com/api/2.0/files/upload_sessions/box-sess-99",
                                   "commit": "https://upload.box.com/api/2.0/files/upload_sessions/box-sess-99/commit",
                                   "abort": "https://upload.box.com/api/2.0/files/upload_sessions/box-sess-99"
                                 }
                               }
                               """)));

        _server.Given(Request.Create().UsingPut().WithPath("/api/2.0/files/upload_sessions/box-sess-99"))
            .RespondWith(
                Response.Create()
                    .WithCallback(req =>
                    {
                        var idx = Interlocked.Increment(ref _receivedParts);
                        var body = req.BodyAsBytes!;
#pragma warning disable CA5350, S4790 // Box Upload Session API requires SHA-1 Digest.
                        var sha = SHA1.HashData(body);
#pragma warning restore CA5350, S4790
                        var expectedDigest = "sha=" + Convert.ToBase64String(sha);
                        var actualDigest = req.Headers?["Digest"].FirstOrDefault();
                        if (!string.Equals(actualDigest, expectedDigest, StringComparison.Ordinal))
                        {
                            return new ResponseMessage
                            {
                                StatusCode = 400,
                            };
                        }

                        var shaHex = Convert.ToHexStringLower(sha);
                        var partJson = string.Create(
                            CultureInfo.InvariantCulture,
                            $$$"""{"part":{"part_id":"p{{{idx}}}","offset":{{{(idx - 1) * PartSize}}},"size":{{{body.Length}}},"sha1":"{{{shaHex}}}"}}""");
                        return JsonMessage(200, partJson);
                    }));

        _server.Given(Request.Create().UsingPost().WithPath("/api/2.0/files/upload_sessions/box-sess-99/commit"))
            .RespondWith(
                Response.Create()
                    .WithCallback(req =>
                    {
                        _seenCommitDigest = req.Headers?["Digest"].FirstOrDefault();
                        var attempt = Interlocked.Increment(ref _commitAttempts);
                        if (attempt == 1)
                        {
                            return new ResponseMessage
                            {
                                StatusCode = 202,
                                Headers = new Dictionary<string, WireMockList<string>>(StringComparer.Ordinal)
                                {
                                    ["Retry-After"] = [with("0")],
                                },
                            };
                        }

                        using var doc = JsonDocument.Parse(req.Body!);
                        var count = doc.RootElement.GetProperty("parts").GetArrayLength();
                        return count == 3
                            ? JsonMessage(201, """{"total_count":1,"entries":[{"id":"88002","etag":"0"}]}""")
                            : new ResponseMessage
                            {
                                StatusCode = 400,
                            };
                    }));

        InitializeStorage("0");
    }

    [When("I write a direct payload to Box key {string}")]
    public async Task WhenWriteDirectAsync(string key)
    {
        await using var source = new MemoryStream(_payload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(key, "image/png", _payload.Length),
            source,
            Token);
    }

    [When("I write a large payload of {int} bytes to Box key {string}")]
    public async Task WhenWriteLargeAsync(
        int size,
        string key)
    {
        _payload = new byte[size];
        Random.Shared.NextBytes(_payload);
#pragma warning disable CA5350, S4790 // Box Upload Session API requires SHA-1 Digest.
        _expectedWholeDigest = "sha=" + Convert.ToBase64String(SHA1.HashData(_payload));
#pragma warning restore CA5350, S4790
        _progress = [];

        await using var source = new MemoryStream(_payload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(key, "application/octet-stream", _payload.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [Then("the Box receipt has id {string} and version {string}")]
    public void ThenReceiptMatches(
        string id,
        string version)
    {
        _receipt.Should().Be(new StorageWriteReceipt(id, version));
    }

    [Then("Box metadata and CDN redirect reads succeed without forwarding bearer tokens")]
    public async Task ThenMetadataAndReadsSucceedAsync()
    {
        _uploadOriginalHost.Should().Be("upload.box.com");

        var metadata = await _storage!.GetMetadataAsync(_receipt!.Id, Token);
        metadata.Length.Should().Be(_payload.Length);
        metadata.Version.Should().Be("3");

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(_receipt.Id), Token))
        {
            full.ContentType.Should().Be("image/png");
            full.Version.Should().Be("\"3\"");
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(_receipt.Id, new StorageByteRange(0, 7)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 7, _payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload[..8]);
        }

        _cdnSawAuthorizationHeader.Should().BeFalse();
    }

    [Then("deleting the Box receipt twice is idempotent")]
    public async Task ThenDeletingTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        _deleteOriginalHost.Should().Be("api.box.com");
        _deleteIfMatch.Should().Be("3");
        _deleteCount.Should().Be(2);
    }

    [Then("Box received all 3 SHA-1 verified parts retried commit and reported progress")]
    public void ThenChunkedAssertionsPass()
    {
        _receivedParts.Should().Be(3);
        _commitAttempts.Should().Be(2);
        _seenCommitDigest.Should().Be(_expectedWholeDigest);
        _progress.Should().Equal(PartSize, 2 * PartSize, _payload.Length);
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
        _handler?.Dispose();
        _server?.Dispose();
    }

    private static ResponseMessage JsonMessage(
        int statusCode,
        string body) =>
        new()
        {
            StatusCode = statusCode,
            Headers = new Dictionary<string, WireMockList<string>>(StringComparer.Ordinal)
            {
                ["Content-Type"] = [with("application/json")],
            },
            BodyData = new BodyData
            {
                DetectedBodyType = BodyType.String,
                BodyAsString = body,
            },
        };

    private void InitializeStorage(string folderId)
    {
        _httpClient?.Dispose();
        _handler?.Dispose();
        _handler = new WireMockForwardingHandler(new Uri(_server!.Url!));
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(_handler);
#pragma warning restore IDISP014
        _storage = new BoxStorage(
            _httpClient,
            new BoxStorageOptions
            {
                FolderId = folderId,
                AccessTokenProvider = static _ => ValueTask.FromResult("box-wire-token"),
            });
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        private readonly Action<long> _onReport = onReport;

        public void Report(long value) => _onReport?.Invoke(value);
    }
}

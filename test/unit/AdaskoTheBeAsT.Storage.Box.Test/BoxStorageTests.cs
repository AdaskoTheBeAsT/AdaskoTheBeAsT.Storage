using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Box.Test;

public sealed class BoxStorageTests
{
    private static readonly string GuidKey =
        new Guid(0x11111111, 0x2222, 0x3333, 0x44, 0x44, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55).ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DirectUploadSendsMultipartAttributesAndDeletesWithIfMatchAsync()
    {
        var routes = new List<string>();
        string? seenIfMatch = null;
        string? seenAttributes = null;

        using var handler = new DelegateHandler(async (
            request,
            ct) =>
        {
            request.Headers.Authorization!.Parameter.Should().Be("box-token");
            routes.Add($"{request.Method.Method} {request.RequestUri!.AbsolutePath}");

            if (request.Method == HttpMethod.Post
                && string.Equals(request.RequestUri.AbsolutePath, "/api/2.0/files/content", StringComparison.Ordinal))
            {
                seenAttributes = await request.Content!.ReadAsStringAsync(ct);
                return JsonReply(
                    HttpStatusCode.Created,
                    """{"total_count":1,"entries":[{"id":"987654","etag":"0"}]}""");
            }

            if (request.Method == HttpMethod.Delete
                && string.Equals(request.RequestUri.AbsolutePath, "/2.0/files/987654", StringComparison.Ordinal))
            {
                seenIfMatch = request.Headers.GetValues("If-Match").Single();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var payload = "hello box"u8.ToArray();
        await using var stream = new MemoryStream(payload);
        var storage = new BoxStorage(
            http,
            new BoxStorageOptions
            {
                FolderId = "12345",
                AccessTokenProvider = TestAccessTokenAsync,
            });
        var progress = new RecordingProgress();

        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "text/plain", payload.Length),
            stream,
            progress,
            Token);
        await storage.DeleteAsync(receipt, Token);

        storage.StoreName.Should().Be("box");
        storage.ProviderName.Should().Be(nameof(Box));
        receipt.Should().Be(new StorageWriteReceipt("987654", "0"));
        seenAttributes.Should().Contain(GuidKey).And.Contain("\"12345\"");
        seenIfMatch.Should().Be("0");
        progress.Counts.Should().Equal(payload.Length);
        routes.Should().Equal("POST /api/2.0/files/content", "DELETE /2.0/files/987654");
    }

    [Fact]
    public async Task ChunkedSessionVerifiesSha1DigestsAndCommitsPartsAsync()
    {
        var payload = new byte[10_005];
        Random.Shared.NextBytes(payload);
#pragma warning disable CA5350, S4790 // Box API uses SHA-1 digests.
        var expectedWholeDigest = "sha=" + Convert.ToBase64String(SHA1.HashData(payload));
#pragma warning restore CA5350, S4790
        var partDigests = new List<string>();
        string? commitDigest = null;
        var partIndex = 0;

        using var handler = new DelegateHandler(async (
            request,
            ct) =>
        {
            if (request.Method == HttpMethod.Post
                && string.Equals(
                    request.RequestUri!.AbsolutePath,
                    "/api/2.0/files/upload_sessions",
                    StringComparison.Ordinal))
            {
                return JsonReply(
                    HttpStatusCode.Created,
                    """
                    {
                      "id": "sess-1",
                      "part_size": 4096,
                      "session_endpoints": {
                        "upload_part": "https://upload.box.com/api/2.0/files/upload_sessions/sess-1",
                        "commit": "https://upload.box.com/api/2.0/files/upload_sessions/sess-1/commit",
                        "abort": "https://upload.box.com/api/2.0/files/upload_sessions/sess-1"
                      }
                    }
                    """);
            }

            if (request.Method == HttpMethod.Put)
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
#pragma warning disable CA5350, S4790
                var shaBytes = SHA1.HashData(bytes);
#pragma warning restore CA5350, S4790
                var digest = "sha=" + Convert.ToBase64String(shaBytes);
                request.Headers.GetValues("Digest").Single().Should().Be(digest);
                partDigests.Add(digest);
                var shaHex = Convert.ToHexStringLower(shaBytes);
                var range = request.Content.Headers.ContentRange!;
                var partJson = string.Create(
                    CultureInfo.InvariantCulture,
                    $$$"""{"part":{"part_id":"p{{{++partIndex}}}","offset":{{{range.From}}},"size":{{{bytes.Length}}},"sha1":"{{{shaHex}}}"}}""");
                return JsonReply(HttpStatusCode.OK, partJson);
            }

            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.EndsWith("/commit", StringComparison.Ordinal))
            {
                commitDigest = request.Headers.GetValues("Digest").Single();
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                doc.RootElement.GetProperty("parts").GetArrayLength().Should().Be(3);
                return JsonReply(
                    HttpStatusCode.Created,
                    """{"total_count":1,"entries":[{"id":"555001","etag":"1"}]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        await using var stream = new MemoryStream(payload);
        var storage = new BoxStorage(
            http,
            new BoxStorageOptions
            {
                FolderId = "0",
                AccessTokenProvider = TestAccessTokenAsync,
                ChunkedUploadThresholdBytes = 4096,
            });
        var progress = new RecordingProgress();

        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "application/octet-stream", payload.Length),
            stream,
            progress,
            Token);

        receipt.Should().Be(new StorageWriteReceipt("555001", "1"));
        partDigests.Should().HaveCount(3);
        commitDigest.Should().Be(expectedWholeDigest);
        progress.Counts.Should().Equal(4096, 8192, 10_005);
    }

    [Fact]
    public async Task ChunkedSessionFailureAbortsAndRejectsUntrustedEndpointAsync()
    {
        var aborted = false;
        using var failHandler = new DelegateHandler((
            request,
            _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(
                    JsonReply(
                        HttpStatusCode.Created,
                        """
                        {
                          "id": "sess-fail",
                          "part_size": 4096,
                          "session_endpoints": {
                            "upload_part": "https://upload.box.com/api/2.0/files/upload_sessions/sess-fail",
                            "commit": "https://upload.box.com/api/2.0/files/upload_sessions/sess-fail/commit",
                            "abort": "https://upload.box.com/api/2.0/files/upload_sessions/sess-fail"
                          }
                        }
                        """));
            }

            if (request.Method == HttpMethod.Put)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            if (request.Method == HttpMethod.Delete)
            {
                aborted = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var failHttp = new HttpClient(failHandler);
#pragma warning restore IDISP014

        var storage = new BoxStorage(
            failHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TestAccessTokenAsync,
                ChunkedUploadThresholdBytes = 4096,
            });
        await using var stream = new MemoryStream(new byte[5000]);
        var fail = async () => await storage.WriteAsync(
            new StorageWriteRequest(GuidKey, "application/octet-stream", 5000),
            stream,
            Token);
        (await fail.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
        aborted.Should().BeTrue();

        using var evilHandler = new DelegateHandler((
            _,
            _) => Task.FromResult(
            JsonReply(
                HttpStatusCode.Created,
                """
                {
                  "id": "sess-evil",
                  "part_size": 4096,
                  "session_endpoints": {
                    "upload_part": "https://attacker.example/upload",
                    "commit": "https://upload.box.com/api/2.0/files/upload_sessions/sess-evil/commit",
                    "abort": "https://upload.box.com/api/2.0/files/upload_sessions/sess-evil"
                  }
                }
                """)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var evilHttp = new HttpClient(evilHandler);
#pragma warning restore IDISP014
        var evilStorage = new BoxStorage(
            evilHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TestAccessTokenAsync,
                ChunkedUploadThresholdBytes = 4096,
            });
        await using var stream2 = new MemoryStream(new byte[5000]);
        var evil = async () => await evilStorage.WriteAsync(
            new StorageWriteRequest(GuidKey, "application/octet-stream", 5000),
            stream2,
            Token);
        (await evil.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
    }

    [Fact]
    public async Task ReadMetadataFollowsRedirectWithoutBearerHandles202RetryAndRangesAsync()
    {
        var payload = "box-streaming-download-bytes"u8.ToArray();
        var apiCalls = 0;

        using var handler = new DelegateHandler((
            request,
            _) =>
        {
            if (string.Equals(request.RequestUri!.Host, "api.box.com", StringComparison.Ordinal))
            {
                request.Headers.Authorization!.Parameter.Should().Be("box-token");

                if (string.Equals(request.RequestUri.AbsolutePath, "/2.0/files/123456", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        JsonReply(
                            HttpStatusCode.OK,
                            """{"id":"123456","size":28,"etag":"1","modified_at":"2026-04-01T10:00:00Z"}"""));
                }

                if (request.RequestUri.AbsolutePath.Contains("/999999", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                if (request.Headers.TryGetValues("If-Match", out var ifMatch)
                    && !string.Equals(ifMatch.Single(), "\"1\"", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
                }

                if (++apiCalls == 1)
                {
                    var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                    accepted.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
                    return Task.FromResult(accepted);
                }

                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://dl.boxcloud.com/d/1/preauth-token/download");
                redirect.Headers.ETag = new EntityTagHeaderValue("\"1\"");
                return Task.FromResult(redirect);
            }

            request.Headers.Authorization.Should().BeNull();
            if (request.Headers.Range is { } range)
            {
                var item = range.Ranges.Single();
                var from = (int)item.From!.Value;
                var to = (int)(item.To ?? (payload.Length - 1));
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
            ok.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(ok);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new BoxStorage(
            http,
            new BoxStorageOptions
            {
                AccessTokenProvider = TestAccessTokenAsync,
            });

        var meta = await storage.GetMetadataAsync("123456", Token);
        meta.Length.Should().Be(28);
        meta.Version.Should().Be("1");

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest("123456"), Token))
        {
            full.Length.Should().Be(payload.Length);
            full.Version.Should().Be("\"1\"");
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var partial = await storage.OpenReadAsync(
                         new StorageReadRequest("123456", new StorageByteRange(0, 2), IfMatch: "\"1\""),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 2, payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal("box"u8.ToArray());
        }

        var missing = async () => await storage.OpenReadAsync(new StorageReadRequest("999999"), Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        var stale = async () => await storage.OpenReadAsync(new StorageReadRequest("123456", IfMatch: "\"0\""), Token);
        (await stale.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.PreconditionFailed);

        var badId = async () => await storage.OpenReadAsync(new StorageReadRequest("not-numeric"), Token);
        (await badId.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidObjectKey);
    }

    [Fact]
    public void ValidatesFolderIdAndRegistersViaDi()
    {
        using var handler = new DelegateHandler((
            _,
            _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        Action nonNumeric = () => _ = new BoxStorage(
            http,
            new BoxStorageOptions
            {
                FolderId = "abc",
                AccessTokenProvider = TestAccessTokenAsync,
            });
        nonNumeric.Should().Throw<ArgumentException>();

        var services = new ServiceCollection();
        services.AddStorageBox(options =>
        {
            options.StoreName = "box-primary";
            options.FolderId = "42";
            options.AccessTokenProvider = TestAccessTokenAsync;
        });

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        resolver.ResolveRead("box-primary").Should().BeOfType<BoxStorage>();
        resolver.ResolveWrite("box-primary").Should().BeOfType<BoxStorage>();
    }

    private static ValueTask<string> TestAccessTokenAsync(CancellationToken token) => ValueTask.FromResult("box-token");

    private static HttpResponseMessage JsonReply(
        HttpStatusCode status,
        string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send = send;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            _send is not null
                ? _send(request, cancellationToken)
                : throw new InvalidOperationException("Handler delegate was null.");
    }

    private sealed class RecordingProgress : IProgress<long>
    {
        public List<long> Counts { get; } = [];

        public void Report(long value) => Counts.Add(value);
    }
}

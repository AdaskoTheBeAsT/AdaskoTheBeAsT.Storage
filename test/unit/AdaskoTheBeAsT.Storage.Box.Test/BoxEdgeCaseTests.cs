using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Box.Test;

public sealed class BoxEdgeCaseTests
{
    private static readonly string GuidKey =
        new Guid(0x22222222, 0x3333, 0x4444, 0x55, 0x55, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66).ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ServiceCollectionExtensionsAndConstructorGuardsWorkAsync()
    {
        using var dummyHandler = new StubHandler((
            _,
            _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var dummyHttp = new HttpClient(dummyHandler);
#pragma warning restore IDISP014

        Action badThreshold = () => _ = new BoxStorage(
            dummyHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
                ChunkedUploadThresholdBytes = 0,
            });
        badThreshold.Should().Throw<ArgumentOutOfRangeException>();

        var services = new ServiceCollection();
        services.AddStorageBox(options => options.StoreName = "box-unconfigured");
        services.AddStorageBox(
            new BoxStorageOptions
            {
                StoreName = "box-direct",
                AccessTokenProvider = TokenProviderAsync,
            });
        services.AddSingleton(dummyHttp);
        services.AddStorageBox(
            new BoxStorageOptions
            {
                StoreName = "box-custom-http",
                AccessTokenProvider = TokenProviderAsync,
            },
            static sp => sp.GetRequiredService<HttpClient>());

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        var unconfigured = resolver.ResolveRead("box-unconfigured");
        unconfigured.Should().BeOfType<BoxStorage>();
        resolver.ResolveRead("box-direct").Should().BeOfType<BoxStorage>();
        resolver.ResolveRead("box-custom-http").Should().BeOfType<BoxStorage>();

        Func<Task> unconfiguredAct = async () => await unconfigured.GetMetadataAsync("12345", Token);
        await unconfiguredAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task DeleteMetadataAndHeaderValidationCoverEdgeCasesAsync()
    {
        var sawIfMatch = false;
        using var handler = new StubHandler((
            request,
            _) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                sawIfMatch = request.Headers.Contains("If-Match");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(JsonReply(HttpStatusCode.OK, "{}"));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new BoxStorage(
            http,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
            });

        var emptyMeta = await storage.GetMetadataAsync("12345", Token);
        emptyMeta.Length.Should().BeNull();
        emptyMeta.Version.Should().BeNull();
        emptyMeta.LastModified.Should().BeNull();

        await storage.DeleteAsync(new StorageWriteReceipt("12345"), Token);
        sawIfMatch.Should().BeFalse();

        Func<Task> crlfVersion = async () => await storage.DeleteAsync(
            new StorageWriteReceipt("12345", "1\r\nX-Injected: bad"),
            Token);
        (await crlfVersion.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidRequest);

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "leaked");
        Func<Task> dirtyAuth = async () =>
        {
            await using var _ = await storage.OpenReadAsync(new StorageReadRequest("12345"), Token);
        };
        await dirtyAuth.Should().ThrowAsync<InvalidOperationException>();

        http.DefaultRequestHeaders.Authorization = null;
        http.DefaultRequestHeaders.Add("Cookie", "sid=1");
        Func<Task> dirtyCookie = async () =>
        {
            await using var _ = await storage.OpenReadAsync(new StorageReadRequest("12345"), Token);
        };
        await dirtyCookie.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://dl.boxcloud.com/file")]
    [InlineData("https://dl.boxcloud.com:8443/file")]
    [InlineData("https://user:pass@dl.boxcloud.com/file")]
    public async Task DownloadRejectsUntrustedRedirectLocationsAsync(string? location)
    {
        using var handler = new StubHandler((
            _,
            _) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            if (location is not null)
            {
                redirect.Headers.Location = new Uri(location);
            }

            return Task.FromResult(redirect);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new BoxStorage(
            http,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
            });

        Func<Task> act = async () =>
        {
            await using var _ = await storage.OpenReadAsync(new StorageReadRequest("12345"), Token);
        };
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
    }

    [Fact]
    public async Task DownloadMapsCdnFailureAndExhausted202RetriesAsync()
    {
        using var cdnFailHandler = new StubHandler((
            request,
            _) =>
        {
            if (string.Equals(request.RequestUri!.Host, "api.box.com", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://dl.boxcloud.com/d/1/download");
                return Task.FromResult(redirect);
            }

            throw new HttpRequestException("CDN unreachable.");
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var cdnFailHttp = new HttpClient(cdnFailHandler);
#pragma warning restore IDISP014
        var cdnFailStorage = new BoxStorage(
            cdnFailHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
            });

        Func<Task> cdnAct = async () =>
        {
            await using var _ = await cdnFailStorage.OpenReadAsync(new StorageReadRequest("12345"), Token);
        };
        (await cdnAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);

        var attempts = 0;
        using var acceptedHandler = new StubHandler((
            _,
            _) =>
        {
            attempts++;
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
            accepted.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
            return Task.FromResult(accepted);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var acceptedHttp = new HttpClient(acceptedHandler);
#pragma warning restore IDISP014
        var acceptedStorage = new BoxStorage(
            acceptedHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
            });

        await using (var exhausted = await acceptedStorage.OpenReadAsync(new StorageReadRequest("12345"), Token))
        {
            exhausted.SupportsRange.Should().BeTrue();
        }

        attempts.Should().Be(6);
    }

    [Fact]
    public async Task ChunkedUploadHandlesMalformedResponsesCommitRetriesAndAbortGoneAsync()
    {
        // Direct upload missing entries
        using var badDirectHandler = new StubHandler((
            _,
            _) => Task.FromResult(JsonReply(HttpStatusCode.Created, "{}")));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var badDirectHttp = new HttpClient(badDirectHandler);
#pragma warning restore IDISP014
        var badDirectStorage = new BoxStorage(
            badDirectHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
            });
        await using var small = new MemoryStream("hi"u8.ToArray());
        Func<Task> badDirectAct = async () => await badDirectStorage.WriteAsync(
            new StorageWriteRequest(GuidKey, "text/plain", small.Length),
            small,
            Token);
        (await badDirectAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // Session missing part_size
        using var badPartSizeHandler = new StubHandler((
            _,
            _) => Task.FromResult(JsonReply(HttpStatusCode.Created, """{"id":"s1","part_size":0}""")));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var badPartSizeHttp = new HttpClient(badPartSizeHandler);
#pragma warning restore IDISP014
        var badPartSizeStorage = new BoxStorage(
            badPartSizeHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
                ChunkedUploadThresholdBytes = 1,
            });
        small.Position = 0;
        Func<Task> badPartSizeAct = async () => await badPartSizeStorage.WriteAsync(
            new StorageWriteRequest(GuidKey, "text/plain", small.Length),
            small,
            Token);
        (await badPartSizeAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // Session missing session_endpoints
        using var badEndpointsHandler = new StubHandler((
            _,
            _) => Task.FromResult(JsonReply(HttpStatusCode.Created, """{"id":"s1","part_size":4}""")));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var badEndpointsHttp = new HttpClient(badEndpointsHandler);
#pragma warning restore IDISP014
        var badEndpointsStorage = new BoxStorage(
            badEndpointsHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
                ChunkedUploadThresholdBytes = 1,
            });
        small.Position = 0;
        Func<Task> badEndpointsAct = async () => await badEndpointsStorage.WriteAsync(
            new StorageWriteRequest(GuidKey, "text/plain", small.Length),
            small,
            Token);
        (await badEndpointsAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // Part upload missing part object triggers abort (returning 410 Gone)
        var abortCalled = false;
        using var badPartHandler = new StubHandler((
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
                          "id": "s2",
                          "part_size": 4,
                          "session_endpoints": {
                            "upload_part": "https://upload.box.com/api/2.0/files/upload_sessions/s2",
                            "commit": "https://upload.box.com/api/2.0/files/upload_sessions/s2/commit",
                            "abort": "https://upload.box.com/api/2.0/files/upload_sessions/s2"
                          }
                        }
                        """));
            }

            if (request.Method == HttpMethod.Put)
            {
                return Task.FromResult(JsonReply(HttpStatusCode.OK, "{}"));
            }

            abortCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var badPartHttp = new HttpClient(badPartHandler);
#pragma warning restore IDISP014
        var badPartStorage = new BoxStorage(
            badPartHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
                ChunkedUploadThresholdBytes = 1,
            });
        small.Position = 0;
        Func<Task> badPartAct = async () => await badPartStorage.WriteAsync(
            new StorageWriteRequest(GuidKey, "text/plain", small.Length),
            small,
            Token);
        (await badPartAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
        abortCalled.Should().BeTrue();

        // Commit 202 Accepted retry then 201 Created
        var commitCalls = 0;
        using var commitRetryHandler = new StubHandler((
            request,
            _) =>
        {
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.EndsWith("/upload_sessions", StringComparison.Ordinal))
            {
                return Task.FromResult(
                    JsonReply(
                        HttpStatusCode.Created,
                        """
                        {
                          "id": "s3",
                          "part_size": 4,
                          "session_endpoints": {
                            "upload_part": "https://upload.box.com/api/2.0/files/upload_sessions/s3",
                            "commit": "https://upload.box.com/api/2.0/files/upload_sessions/s3/commit",
                            "abort": "https://upload.box.com/api/2.0/files/upload_sessions/s3"
                          }
                        }
                        """));
            }

            if (request.Method == HttpMethod.Put)
            {
                return Task.FromResult(JsonReply(HttpStatusCode.OK, """{"part":{"part_id":"p1"}}"""));
            }

            if (++commitCalls == 1)
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
                return Task.FromResult(accepted);
            }

            return Task.FromResult(
                JsonReply(HttpStatusCode.Created, """{"entries":[{"id":"777","etag":""}]}"""));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var commitRetryHttp = new HttpClient(commitRetryHandler);
#pragma warning restore IDISP014
        var commitRetryStorage = new BoxStorage(
            commitRetryHttp,
            new BoxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
                ChunkedUploadThresholdBytes = 1,
            });
        small.Position = 0;
        var receipt = await commitRetryStorage.WriteAsync(
            new StorageWriteRequest(GuidKey, "text/plain", small.Length),
            small,
            Token);
        receipt.Should().Be(new StorageWriteReceipt("777"));
        commitCalls.Should().Be(2);
    }

    private static ValueTask<string> TokenProviderAsync(CancellationToken token) => ValueTask.FromResult("box-tok");

    private static HttpResponseMessage JsonReply(
        HttpStatusCode status,
        string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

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

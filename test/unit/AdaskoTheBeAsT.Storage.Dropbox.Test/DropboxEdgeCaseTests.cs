using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Dropbox.Test;

public sealed class DropboxEdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ServiceCollectionExtensionsCoverAllOverloadsAsync()
    {
        using var handler = new StubHandler((
            _,
            _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var customHttp = new HttpClient(handler);
#pragma warning restore IDISP014

        var services = new ServiceCollection();
        services.AddStorageDropbox(options => options.StoreName = "dbx-unconfigured");
        services.AddStorageDropbox(
            new DropboxStorageOptions
            {
                StoreName = "dbx-direct",
                AccessTokenProvider = TokenProviderAsync,
            });
        services.AddSingleton(customHttp);
        services.AddStorageDropbox(
            new DropboxStorageOptions
            {
                StoreName = "dbx-custom",
                AccessTokenProvider = TokenProviderAsync,
            },
            static sp => sp.GetRequiredService<HttpClient>());

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        var unconfigured = resolver.ResolveRead("dbx-unconfigured");
        unconfigured.Should().BeOfType<DropboxStorage>();
        resolver.ResolveRead("dbx-direct").Should().BeOfType<DropboxStorage>();
        resolver.ResolveRead("dbx-custom").Should().BeOfType<DropboxStorage>();

        Func<Task> unconfiguredAct = async () => await unconfigured.GetMetadataAsync("doc.txt", Token);
        await unconfiguredAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("/a/../b")]
    [InlineData("/a/./b")]
    [InlineData("/a\0b")]
    public void InvalidFolderPathsThrowArgumentException(string folder)
    {
        using var handler = new StubHandler((
            _,
            _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        Action act = () => _ = new DropboxStorage(
            http,
            new DropboxStorageOptions
            {
                Folder = folder,
                AccessTokenProvider = TokenProviderAsync,
            });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task DeleteResolveReadPathAndConflictDetectionCoverEdgeCasesAsync()
    {
        string? lastDeleteBody = null;
        string? lastMetaPath = null;
        var mode = 0;

        using var handler = new StubHandler(async (
            request,
            ct) =>
        {
            var route = request.RequestUri!.Segments[^1];
            if (string.Equals(route, "delete_v2", StringComparison.Ordinal))
            {
                lastDeleteBody = await request.Content!.ReadAsStringAsync(ct);
                return mode == 0
                    ? new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(
                            """{"error":{"path_lookup":{".tag":"not_found"}}}""",
                            Encoding.UTF8,
                            "application/json"),
                    }
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                    };
            }

            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            lastMetaPath = doc.RootElement.GetProperty("path").GetString();

            return mode switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(
                        """{"error_summary":"path/not_found/.."}""",
                        Encoding.UTF8,
                        "application/json"),
                },
                2 => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("not-json", Encoding.UTF8, "text/plain"),
                },
                _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(
                        """{"error":{"other":{".tag":"busy"}}}""",
                        Encoding.UTF8,
                        "application/json"),
                },
            };
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new DropboxStorage(
            http,
            new DropboxStorageOptions
            {
                Folder = "/Incoming/",
                AccessTokenProvider = TokenProviderAsync,
            });

        // Control character in id: key is rejected
        Func<Task> badId = async () => await storage.GetMetadataAsync("id:abc\n", Token);
        (await badId.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidObjectKey);

        // id: delete without rev is rejected
        Func<Task> missingRev = async () => await storage.DeleteAsync(new StorageWriteReceipt("id:abc"), Token);
        (await missingRev.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidRequest);

        // Path-based delete handles path_lookup not_found conflict idempotently
        mode = 0;
        await storage.DeleteAsync(new StorageWriteReceipt("reports/file.txt"), Token);
        lastDeleteBody.Should().Be("""{"path":"/Incoming/reports/file.txt"}""");

        // error_summary path/not_found maps to NotFound
        mode = 1;
        Func<Task> summaryNotFound = async () => await storage.GetMetadataAsync("reports/file.txt", Token);
        (await summaryNotFound.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
        lastMetaPath.Should().Be("/Incoming/reports/file.txt");

        // Malformed JSON conflict is not NotFound -> IoFailure
        mode = 2;
        Func<Task> badJsonConflict = async () => await storage.GetMetadataAsync("reports/file.txt", Token);
        (await badJsonConflict.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // Non-not-found conflict JSON -> IoFailure
        mode = 3;
        Func<Task> otherConflict = async () => await storage.GetMetadataAsync("reports/file.txt", Token);
        (await otherConflict.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
    }

    [Fact]
    public async Task DownloadHandlesMalformedHeaderIfMatchVariantsAndEmptyOverwriteWriteAsync()
    {
        var scenario = 0;
        string? finishArgs = null;

        using var handler = new StubHandler((
            request,
            _) =>
        {
            var route = request.RequestUri!.Segments[^1];
            if (string.Equals(route, "start", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonReply("""{"session_id":"s1"}"""));
            }

            if (string.Equals(route, "finish", StringComparison.Ordinal))
            {
                finishArgs = request.Headers.GetValues("Dropbox-API-Arg").Single();
                return Task.FromResult(JsonReply("""{"id":"id:empty","rev":"r0"}"""));
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("abc"u8.ToArray()),
            };
            if (scenario == 1)
            {
                response.Headers.TryAddWithoutValidation("Dropbox-API-Result", "   ");
            }
            else if (scenario == 2)
            {
                response.Headers.TryAddWithoutValidation("Dropbox-API-Result", "{not-json");
                response.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
            }

            return Task.FromResult(response);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new DropboxStorage(
            http,
            new DropboxStorageOptions
            {
                AccessTokenProvider = TokenProviderAsync,
            });

        // Missing Dropbox-API-Result with wildcard If-Match succeeds
        scenario = 0;
        await using (var r0 = await storage.OpenReadAsync(new StorageReadRequest("a.txt", IfMatch: "*"), Token))
        {
            r0.Version.Should().BeNull();
        }

        // Whitespace header and non-wildcard If-Match fails PreconditionFailed
        scenario = 1;
        Func<Task> noVersion = async () =>
        {
            await using var _ = await storage.OpenReadAsync(new StorageReadRequest("a.txt", IfMatch: "rev-1"), Token);
        };
        (await noVersion.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);

        // Malformed header falls back to ETag and matches unquoted If-Match
        scenario = 2;
        await using (var r2 = await storage.OpenReadAsync(new StorageReadRequest("a.txt", IfMatch: "etag-1"), Token))
        {
            r2.Length.Should().Be(3);
        }

        // Empty overwrite upload commits in a single finish call
        await using var empty = new MemoryStream();
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest("empty.bin", "application/octet-stream", 0, Overwrite: true),
            empty,
            Token);
        receipt.Should().Be(new StorageWriteReceipt("id:empty", "r0"));
        finishArgs.Should().Contain("\"mode\":\"overwrite\"").And.Contain("\"strict_conflict\":false");
    }

    private static ValueTask<string> TokenProviderAsync(CancellationToken token) => ValueTask.FromResult("dbx-tok");

    private static HttpResponseMessage JsonReply(string json) =>
        new(HttpStatusCode.OK)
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

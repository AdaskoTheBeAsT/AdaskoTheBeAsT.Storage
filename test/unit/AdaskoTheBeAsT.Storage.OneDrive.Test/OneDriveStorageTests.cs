using System;
using System.Collections.Generic;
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
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.OneDrive.Test;

public sealed class OneDriveStorageTests
{
    private const int FragmentSize = 16 * 320 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UploadSessionStreamsFragmentsWithoutAuthHeaderAndDeletesWithIfMatchAsync()
    {
        var calls = new List<string>();
        using var handler = new Transport(async (
            request,
            ct) =>
        {
            calls.Add($"{request.Method.Method} {request.RequestUri!.Host}{request.RequestUri.AbsolutePath}");

            if (request.Method == HttpMethod.Post)
            {
                request.Headers.Authorization!.Parameter.Should().Be("od-token");
                request.RequestUri.AbsolutePath.Should()
                    .Be("/v1.0/users/alice%40contoso.com/drive/root:/Incoming/reports/q1.bin:/createUploadSession");
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                doc.RootElement.GetProperty("item")
                    .GetProperty("@microsoft.graph.conflictBehavior")
                    .GetString()
                    .Should()
                    .Be("fail");
                return Reply(
                    HttpStatusCode.OK,
                    """{"uploadUrl":"https://contoso-my.sharepoint.com/upload/session-1"}""");
            }

            if (request.Method == HttpMethod.Put)
            {
                request.Headers.Authorization.Should().BeNull();
                var range = request.Content!.Headers.ContentRange!;
                if (range.To < range.Length - 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                }

                return Reply(HttpStatusCode.Created, """{"id":"item-42","eTag":"\"etag-42\""}""");
            }

            if (request.Method == HttpMethod.Delete)
            {
                request.Headers.Authorization!.Parameter.Should().Be("od-token");
                request.Headers.IfMatch.ToString().Should().Be("\"etag-42\"");
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var payload = new byte[FragmentSize + 9];
        await using var stream = new MemoryStream(payload);
        var storage = new OneDriveStorage(
            http,
            new StaticCredential("od-token"),
            new OneDriveStorageOptions
            {
                Target = OneDriveDriveTarget.User("alice@contoso.com"),
                Folder = "Incoming",
            });

        var progress = new RecordingProgress();
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest("reports/q1.bin", "application/octet-stream", payload.Length),
            stream,
            progress,
            Token);
        await storage.DeleteAsync(receipt, Token);

        receipt.Should().Be(new StorageWriteReceipt("item-42", "\"etag-42\""));
        progress.Counts.Should().Equal(FragmentSize, payload.Length);
        calls.Should()
            .Equal(
                "POST graph.microsoft.com/v1.0/users/alice%40contoso.com/drive/root:/Incoming/reports/q1.bin:/createUploadSession",
                "PUT contoso-my.sharepoint.com/upload/session-1",
                "PUT contoso-my.sharepoint.com/upload/session-1",
                "DELETE graph.microsoft.com/v1.0/users/alice%40contoso.com/drive/items/item-42");
    }

    [Fact]
    public async Task FragmentFailureCancelsUploadSessionAndNonHttpsUploadUrlIsRejectedAsync()
    {
        var cancelled = false;
        using var handler = new Transport((
            request,
            _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(
                    Reply(HttpStatusCode.OK, """{"uploadUrl":"https://onedrive.live.com/upload/sess-fail"}"""));
            }

            if (request.Method == HttpMethod.Put)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            if (request.Method == HttpMethod.Delete)
            {
                request.Headers.Authorization.Should().BeNull();
                cancelled = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new OneDriveStorage(http, _ => ValueTask.FromResult("tok"));
        await using var stream = new MemoryStream("abc"u8.ToArray());
        Func<Task> act = async () => await storage.WriteAsync(
            new StorageWriteRequest("a.txt", "text/plain", 3),
            stream,
            Token);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);
        cancelled.Should().BeTrue();

        using var badHandler = new Transport((
                _,
                _) =>
            Task.FromResult(Reply(HttpStatusCode.OK, """{"uploadUrl":"http://insecure.example/upload"}""")));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var httpBadUrl = new HttpClient(badHandler);
#pragma warning restore IDISP014
        var badStorage = new OneDriveStorage(httpBadUrl, _ => ValueTask.FromResult("tok"));
        await using var stream2 = new MemoryStream("abc"u8.ToArray());
        Func<Task> badAct = async () => await badStorage.WriteAsync(
            new StorageWriteRequest("a.txt", "text/plain", 3),
            stream2,
            Token);
        await badAct.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task FollowsRedirectWithoutForwardingBearerTokenGetsMetadataAndSupportsRangesAsync()
    {
        var payload = "onedrive-streaming-download-payload"u8.ToArray();
        var calls = new List<string>();
        using var handler = new Transport((
            request,
            _) =>
        {
            calls.Add($"{request.Method.Method} {request.RequestUri!.Host}{request.RequestUri.AbsolutePath}");

            if (string.Equals(request.RequestUri.Host, "graph.microsoft.com", StringComparison.Ordinal))
            {
                request.Headers.Authorization!.Parameter.Should().Be("od-token");
                if (request.RequestUri.AbsolutePath.Contains("missing", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                if (!request.RequestUri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        Reply(
                            HttpStatusCode.OK,
                            """{"id":"item-1","name":"a.bin","size":35,"eTag":"\"od-etag\"","file":{"mimeType":"application/octet-stream"}}"""));
                }

                if (request.Headers.TryGetValues("If-Match", out var ifMatch)
                    && !string.Equals(ifMatch.Single(), "\"od-etag\"", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
                }

                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://contoso-my.sharepoint.com/preauth/file-1");
                redirect.Headers.ETag = new EntityTagHeaderValue("\"od-etag\"");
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
            ok.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(ok);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new OneDriveStorage(http, _ => ValueTask.FromResult("od-token"));

        var metadata = await storage.GetMetadataAsync("item-1", Token);
        metadata.StoreName.Should().Be("onedrive");
        metadata.Length.Should().Be(35);
        metadata.Version.Should().Be("\"od-etag\"");
        metadata.ContentType.Should().Be("application/octet-stream");

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest("item-1"), Token))
        {
            full.Length.Should().Be(payload.Length);
            full.Version.Should().Be("\"od-etag\"");
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var partial = await storage.OpenReadAsync(
                         new StorageReadRequest("item-1", new StorageByteRange(0, 7), "\"od-etag\""),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 7, payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload[..8]);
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

        calls.Should().Contain("GET graph.microsoft.com/v1.0/me/drive/items/item-1/content");
        calls.Should().Contain("GET contoso-my.sharepoint.com/preauth/file-1");
    }

    [Fact]
    public async Task ResolverResolvesDriveIdsAndRejectsDirtyClientHeadersAsync()
    {
        using var handler = new Transport((
            request,
            _) =>
        {
            var id = request.RequestUri!.AbsolutePath.StartsWith("/v1.0/me/", StringComparison.Ordinal)
                ? "drive-me"
                : "drive-bob";
            return Task.FromResult(Reply(HttpStatusCode.OK, $$"""{"id":"{{id}}"}"""));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var resolver = new OneDriveDriveResolver(http, new StaticCredential("tok"));
        (await resolver.ResolveMeDriveIdAsync(Token)).Should().Be("drive-me");
        (await resolver.ResolveUserDriveIdAsync("bob@contoso.com", Token)).Should().Be("drive-bob");

        using var dirtyHandler = new Transport((
            _,
            _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var dirtyHttp = new HttpClient(dirtyHandler);
#pragma warning restore IDISP014
        dirtyHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "leaked");
        var dirtyStorage = new OneDriveStorage(dirtyHttp, _ => ValueTask.FromResult("tok"));
        Func<Task> dirtyAct = async () =>
        {
            await using var _ = await dirtyStorage.OpenReadAsync(new StorageReadRequest("item-1"), Token);
        };
        await dirtyAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task RegistersViaDependencyInjectionAndResolvesReadAndWriteAsync()
    {
        var services = new ServiceCollection();
        services.AddStorageOneDrive(
            _ => new StaticCredential("tok"),
            options =>
            {
                options.Target = OneDriveDriveTarget.Drive("b!123");
                options.Folder = "Vault";
            });

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();

        var read = resolver.ResolveRead(OneDriveStorageOptions.DefaultStoreName);
        read.Should().BeOfType<OneDriveStorage>();
        read.ProviderName.Should().Be(nameof(OneDrive));
        resolver.ResolveWrite(OneDriveStorageOptions.DefaultStoreName).Should().BeSameAs(read);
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

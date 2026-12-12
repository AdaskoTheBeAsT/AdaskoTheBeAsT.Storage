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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Dropbox.Test;

public sealed class DropboxStorageTests
{
    private const int PartSize = 8 * 1024 * 1024;

    private static readonly string GuidKey =
        new Guid(0x11111111, 0x2222, 0x3333, 0x44, 0x44, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55).ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WriteAppendsThenCommitsCreateOnlyAndDeletesWithRevisionAsync()
    {
        var routes = new List<string>();
        using var handler = new DelegateHandler(async (
            request,
            ct) =>
        {
            request.Headers.Authorization!.Parameter.Should().Be("test-token");
            var route = request.RequestUri!.Segments[^1];
            routes.Add(route);
            if (string.Equals(route, "delete_v2", StringComparison.Ordinal))
            {
                (await request.Content!.ReadAsStringAsync(ct)).Should()
                    .Be("""{"path":"id:dropbox","parent_rev":"r1"}""");
                return JsonReply("{}");
            }

            using var args = JsonDocument.Parse(request.Headers.GetValues("Dropbox-API-Arg").Single());
            if (string.Equals(route, "start", StringComparison.Ordinal))
            {
                return JsonReply("""{"session_id":"session"}""");
            }

            args.RootElement.GetProperty("cursor")
                .GetProperty("offset")
                .GetInt64()
                .Should()
                .Be(string.Equals(route, "append_v2", StringComparison.Ordinal) ? 0 : PartSize);
            if (string.Equals(route, "append_v2", StringComparison.Ordinal))
            {
                return JsonReply("null");
            }

            var commit = args.RootElement.GetProperty("commit");
            commit.GetProperty("path").GetString().Should().Be("/Incoming/reports/" + GuidKey);
            commit.GetProperty("mode").GetString().Should().Be("add");
            commit.GetProperty("autorename").GetBoolean().Should().BeFalse();
            commit.GetProperty("strict_conflict").GetBoolean().Should().BeTrue();
            return JsonReply("""{"id":"id:dropbox","rev":"r1"}""");
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014
        await using var data = new MemoryStream(new byte[PartSize + 3]);

        var storage = new DropboxStorage(
            http,
            new DropboxStorageOptions
            {
                Folder = "/Incoming",
                AccessTokenProvider = TestAccessTokenAsync,
            });
        var progress = new RecordingProgress();
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest("reports/" + GuidKey, "text/plain", data.Length),
            data,
            progress,
            Token);
        await storage.DeleteAsync(receipt, Token);

        storage.StoreName.Should().Be("dropbox");
        storage.ProviderName.Should().Be(nameof(Dropbox));
        receipt.Should().Be(new StorageWriteReceipt("id:dropbox", "r1"));
        routes.Should().Equal("start", "append_v2", "finish", "delete_v2");
        progress.Counts.Should().Equal(PartSize, PartSize + 3);
    }

    [Fact]
    public async Task ReadMetadataFullRangeIfMatchAndMapsConflictNotFoundAsync()
    {
        var payload = "dropbox-content-download-bytes"u8.ToArray();
        const string apiResult =
            """{"name":"doc.bin","id":"id:abc","rev":"rev-99","size":30,"server_modified":"2026-04-01T12:00:00Z"}""";

        using var handler = new DelegateHandler(async (
            request,
            ct) =>
        {
            request.Headers.Authorization!.Parameter.Should().Be("dbx-token");
            if (string.Equals(request.RequestUri!.AbsolutePath, "/2/files/get_metadata", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var metaPath = body.RootElement.GetProperty("path").GetString();
                if (string.Equals(metaPath, "id:missing", StringComparison.Ordinal))
                {
                    return ConflictNotFound();
                }

                return JsonReply(apiResult);
            }

            using var arg = JsonDocument.Parse(request.Headers.GetValues("Dropbox-API-Arg").Single());
            var path = arg.RootElement.GetProperty("path").GetString();
            if (string.Equals(path, "id:missing", StringComparison.Ordinal))
            {
                return ConflictNotFound();
            }

            if (request.Headers.Range is { } range)
            {
                var item = range.Ranges.Single();
                var from = (int)item.From!.Value;
                var to = (int)Math.Min(item.To ?? (payload.Length - 1), payload.Length - 1);
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[from..(to + 1)]),
                };
                partial.Headers.Add("Dropbox-API-Result", apiResult);
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
                return partial;
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            ok.Headers.Add("Dropbox-API-Result", apiResult);
            return ok;
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new DropboxStorage(
            http,
            new DropboxStorageOptions
            {
                AccessTokenProvider = _ => ValueTask.FromResult("dbx-token"),
            });

        var meta = await storage.GetMetadataAsync("id:abc", Token);
        meta.Length.Should().Be(30);
        meta.Version.Should().Be("rev-99");
        meta.LastModified.Should().Be(new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero));

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest("id:abc"), Token))
        {
            full.Length.Should().Be(payload.Length);
            full.Version.Should().Be("rev-99");
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var partial = await storage.OpenReadAsync(
                         new StorageReadRequest("id:abc", new StorageByteRange(0, 6), IfMatch: "rev-99"),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 6, payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal("dropbox"u8.ToArray());
        }

        var missingMeta = async () => await storage.GetMetadataAsync("id:missing", Token);
        (await missingMeta.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        var missing = async () => await storage.OpenReadAsync(new StorageReadRequest("id:missing"), Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        var stale = async () =>
            await storage.OpenReadAsync(new StorageReadRequest("id:abc", IfMatch: "rev-old"), Token);
        (await stale.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.PreconditionFailed);
    }

    [Fact]
    public void ValidatesFolderAndRegistersViaDi()
    {
        using var handler = new DelegateHandler((
            _,
            _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        Action relativeFolder = () => _ = new DropboxStorage(
            http,
            new DropboxStorageOptions
            {
                Folder = "relative/path",
                AccessTokenProvider = TestAccessTokenAsync,
            });
        relativeFolder.Should().Throw<ArgumentException>();

        var services = new ServiceCollection();
        services.AddStorageDropbox(options =>
        {
            options.StoreName = "dbx-primary";
            options.Folder = "/Incoming";
            options.AccessTokenProvider = TestAccessTokenAsync;
        });

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        resolver.ResolveRead("dbx-primary").Should().BeOfType<DropboxStorage>();
        resolver.ResolveWrite("dbx-primary").Should().BeOfType<DropboxStorage>();
    }

    private static ValueTask<string> TestAccessTokenAsync(CancellationToken token) =>
        ValueTask.FromResult("test-token");

    private static HttpResponseMessage JsonReply(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage ConflictNotFound() =>
        new(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                """{"error_summary":"path/not_found/..","error":{".tag":"path","path":{".tag":"not_found"}}}""",
                Encoding.UTF8,
                "application/json"),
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

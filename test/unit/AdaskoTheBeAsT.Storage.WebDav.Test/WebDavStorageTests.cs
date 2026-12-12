using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

namespace AdaskoTheBeAsT.Storage.WebDav.Test;

public sealed class WebDavStorageTests
{
    private static readonly string Key =
        new Guid(0x11111111, 0x2222, 0x3333, 0x44, 0x44, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55).ToString("N");

    private static readonly string MissingKey =
        new Guid(0x22222222, 0x2222, 0x3333, 0x44, 0x44, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55).ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WritePutsPartialMovesWithOverwriteFalseGetsMetadataAndDeletesWithIfMatchAsync()
    {
        var requests = new List<RecordedRequest>();
        byte[]? uploadedBytes = null;
        string? partialPath = null;

        using var transport = new Transport(async (
            request,
            ct) =>
        {
            var dest = request.Headers.TryGetValues("Destination", out var destValues) ? destValues.Single() : null;
            var overwrite = request.Headers.TryGetValues("Overwrite", out var ovValues) ? ovValues.Single() : null;
            var ifMatch = request.Headers.IfMatch.Count > 0 ? request.Headers.IfMatch.ToString() : null;
            requests.Add(
                new RecordedRequest(
                    request.Method.Method,
                    request.RequestUri!.AbsoluteUri,
                    dest,
                    overwrite,
                    ifMatch,
                    request.Headers.Authorization?.ToString()));

            if (request.Method == HttpMethod.Put)
            {
                partialPath = request.RequestUri.AbsoluteUri;
                uploadedBytes = await request.Content!.ReadAsByteArrayAsync(ct);
                request.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
                request.Content.Headers.ContentLength.Should().Be(140_000);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (string.Equals(request.Method.Method, "MOVE", StringComparison.Ordinal))
            {
                request.RequestUri.AbsoluteUri.Should().Be(partialPath);
                dest.Should().Be($"https://dav.example.test/remote.php/dav/files/app/incoming/{Key}");
                overwrite.Should().Be("F");
                var reply = new HttpResponseMessage(HttpStatusCode.Created);
                reply.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
                return reply;
            }

            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
                head.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
                head.Content.Headers.ContentLength = 140_000;
                head.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return head;
            }

            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(transport);
#pragma warning restore IDISP014

        var payload = new byte[140_000];
        Random.Shared.NextBytes(payload);
        await using var stream = new MemoryStream(payload);
        var storage = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://dav.example.test/remote.php/dav/files/app"),
                Directory = "incoming",
                AuthenticateAsync = WebDavAuthentication.Basic("uploader", "s3cr3t"),
            });

        storage.StoreName.Should().Be("webdav");
        storage.ProviderName.Should().Be(nameof(WebDav));

        var progress = new RecordingProgress();
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(Key, "image/png", payload.Length),
            stream,
            progress,
            Token);

        var metadata = await storage.GetMetadataAsync(Key, Token);
        metadata.Length.Should().Be(140_000);
        metadata.ContentType.Should().Be("image/png");
        metadata.Version.Should().Be("\"etag-1\"");

        await storage.DeleteAsync(receipt, Token);

        receipt.Id.Should().Be(Key);
        receipt.Version.Should().Be("\"etag-1\"");
        uploadedBytes.Should().Equal(payload);
        progress.Counts.Should().NotBeEmpty();
        progress.Counts[^1].Should().Be(payload.Length);
        requests.Select(r => r.Method).Should().Equal("PUT", "MOVE", "HEAD", "DELETE");
        var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("uploader:s3cr3t"));
        requests.Should().OnlyContain(r => r.Auth == expectedAuth);
        requests[3].IfMatch.Should().Be("\"etag-1\"");
    }

    [Fact]
    public async Task MovePreconditionFailureDeletesPartialAndMapsAlreadyExistsAsync()
    {
        var methods = new List<(string Method, string Uri)>();
        using var transport = new Transport((
            request,
            _) =>
        {
            methods.Add((request.Method.Method, request.RequestUri!.AbsoluteUri));
            return Task.FromResult(
                request.Method.Method switch
                {
                    "PUT" => new HttpResponseMessage(HttpStatusCode.Created),
                    "MOVE" => new HttpResponseMessage(HttpStatusCode.PreconditionFailed),
                    "DELETE" => new HttpResponseMessage(HttpStatusCode.NoContent),
                    _ => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                });
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(transport);
#pragma warning restore IDISP014

        var storage = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://dav.example.test/files/"),
                AuthenticateAsync = WebDavAuthentication.Bearer(_ => ValueTask.FromResult("tok-123")),
            });

        await using var stream = new MemoryStream("hello"u8.ToArray());
        var act = async () => await storage.WriteAsync(
            new StorageWriteRequest(Key, "text/plain", stream.Length),
            stream,
            Token);

        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);
        methods.Select(m => m.Method).Should().Equal("PUT", "MOVE", "DELETE");
        methods[2].Uri.Should().Be(methods[0].Uri).And.EndWith(".partial");
    }

    [Fact]
    public async Task EnsureDirectoryExistsIssuesMkcolForDirectoryAndKeySegmentsAsync()
    {
        var mkcols = new List<string>();
        using var transport = new Transport((
            request,
            _) =>
        {
            if (string.Equals(request.Method.Method, "MKCOL", StringComparison.Ordinal))
            {
                mkcols.Add(request.RequestUri!.AbsoluteUri);
                return Task.FromResult(
                    new HttpResponseMessage(
                        mkcols.Count == 1 ? HttpStatusCode.MethodNotAllowed : HttpStatusCode.Created));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(transport);
#pragma warning restore IDISP014

        var storage = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://dav.example.test/root"),
                Directory = "2026/incoming",
                EnsureDirectoryExists = true,
            });

        await using var stream = new MemoryStream("ok"u8.ToArray());
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest("nested/a.txt", "text/plain", stream.Length),
            stream,
            Token);

        receipt.Id.Should().Be("nested/a.txt");
        mkcols.Should()
            .Equal(
                "https://dav.example.test/root/2026/",
                "https://dav.example.test/root/2026/incoming/",
                "https://dav.example.test/root/2026/incoming/nested/");
    }

    [Fact]
    public async Task OpenReadStreamsFullRangeAndMapsErrorsAsync()
    {
        var payload = "0123456789abcdefghij"u8.ToArray();
        using var transport = new Transport((
            request,
            _) =>
        {
            request.Method.Should().Be(HttpMethod.Get);
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Authorization.Parameter.Should().Be("dav-tok");

            if (request.RequestUri!.AbsolutePath.EndsWith($"/{MissingKey}", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Headers.TryGetValues("If-Match", out var ifMatch)
                && !string.Equals(ifMatch.Single(), "\"etag-1\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
            }

            if (request.Headers.Range is { } range)
            {
                var item = range.Ranges.Single();
                var from = item.From!.Value;
                if (from >= payload.Length)
                {
                    var oob = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        Content = new ByteArrayContent([]),
                    };
                    oob.Content.Headers.ContentRange = new ContentRangeHeaderValue(payload.Length);
                    return Task.FromResult(oob);
                }

                var to = Math.Min(item.To ?? payload.Length - 1, payload.Length - 1);
                var slice = payload[(int)from..((int)to + 1)];
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice),
                };
                partial.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
                partial.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
                return Task.FromResult(partial);
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            ok.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
            ok.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            return Task.FromResult(ok);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(transport);
#pragma warning restore IDISP014

        var storage = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://dav.example.test/files"),
                Directory = "incoming",
                AuthenticateAsync = WebDavAuthentication.Bearer(_ => ValueTask.FromResult("dav-tok")),
            });

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest(Key), Token))
        {
            full.Length.Should().Be(payload.Length);
            full.Version.Should().Be("\"etag-1\"");
            full.ContentType.Should().Be("text/plain");
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var partial = await storage.OpenReadAsync(
                         new StorageReadRequest(Key, new StorageByteRange(5, 14), IfMatch: "\"etag-1\""),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(5, 14, payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload[5..15]);
        }

        var notFound = async () => await storage.OpenReadAsync(new StorageReadRequest(MissingKey), Token);
        (await notFound.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        var stale = async () =>
            await storage.OpenReadAsync(new StorageReadRequest(Key, IfMatch: "\"etag-old\""), Token);
        (await stale.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.PreconditionFailed);

        var oobAct = async () =>
            await storage.OpenReadAsync(new StorageReadRequest(Key, new StorageByteRange(999)), Token);
        var oobEx = (await oobAct.Should().ThrowAsync<StorageException>()).Which;
        oobEx.Error.Should().Be(StorageError.RangeNotSatisfiable);
        oobEx.TotalLength.Should().Be(payload.Length);
    }

    [Fact]
    public async Task DeleteTreatsNotFoundAsIdempotentSuccessAsync()
    {
        using var transport = new Transport((
            _,
            _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(transport);
#pragma warning restore IDISP014
        var storage = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://dav.example.test/root/"),
            });

        var act = async () => await storage.DeleteAsync(new StorageWriteReceipt(Key), Token);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void RejectsHttpUnlessExplicitlyAllowedAndRejectsInvalidPaths()
    {
        using var transport = new Transport((
            _,
            _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(transport);
#pragma warning restore IDISP014

        Action httpBlocked = () => _ = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("http://dav.example.test/root"),
            });
        httpBlocked.Should().Throw<ArgumentException>();

        Action httpAllowed = () => _ = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("http://dav.example.test/root"),
                AllowInsecureHttp = true,
            });
        httpAllowed.Should().NotThrow();

        Action traversal = () => _ = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://dav.example.test/root"),
                Directory = "incoming/../secret",
            });
        traversal.Should().Throw<ArgumentException>();

        Action userInfo = () => _ = new WebDavStorage(
            http,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://user:pass@dav.example.test/root"),
            });
        userInfo.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AddStorageWebDavRegistersAndResolvesStore()
    {
        var services = new ServiceCollection();
        services.AddStorageWebDav(
            new WebDavStorageOptions
            {
                StoreName = "nextcloud",
                BaseUri = new Uri("https://dav.example.test/files"),
            });

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        var read = resolver.ResolveRead("nextcloud");
        var write = resolver.ResolveWrite("nextcloud");

        read.Should().BeOfType<WebDavStorage>();
        write.Should().BeSameAs(read);
        read.StoreName.Should().Be("nextcloud");
        read.ProviderName.Should().Be(nameof(WebDav));
    }

    private sealed record RecordedRequest(
        string Method,
        string Uri,
        string? Destination,
        string? Overwrite,
        string? IfMatch,
        string? Auth);

    private sealed class Transport(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send.Invoke(request, cancellationToken);
    }

    private sealed class RecordingProgress : IProgress<long>
    {
        public List<long> Counts { get; } = [];

        public void Report(long value) => Counts.Add(value);
    }
}

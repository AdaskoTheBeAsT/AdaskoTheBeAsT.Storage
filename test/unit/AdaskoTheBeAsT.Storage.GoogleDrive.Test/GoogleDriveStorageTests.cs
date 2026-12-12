using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace AdaskoTheBeAsT.Storage.GoogleDrive.Test;

public sealed class GoogleDriveStorageTests
{
    private const int PartSize = 8 * 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumableUploadValidatesAcknowledgedRangeAndTrashesOnDeleteAsync(bool badRange)
    {
        var routes = new List<string>();
        using var handler = new Transport(async (
            request,
            token) =>
        {
            request.Headers.Authorization!.Parameter.Should().Be("test-token");
            routes.Add(request.Method.Method);
            switch (routes.Count)
            {
                case 1:
                    request.RequestUri!.AbsolutePath.Should().EndWith("/generateIds");
                    return Reply("""{"ids":["drive-id"]}""");
                case 2:
                    var content = await request.Content!.ReadAsStringAsync(token);
                    content.Should().Contain("reports/q1.txt").And.Contain("drive-id").And.Contain("folder-1");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Headers =
                        {
                            Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=test"),
                        },
                    };
                case 3:
                    request.Content!.Headers.ContentRange!.ToString()
                        .Should()
                        .Be(string.Create(CultureInfo.InvariantCulture, $"bytes 0-{PartSize - 1}/{PartSize + 3}"));
                    return new HttpResponseMessage(HttpStatusCode.PermanentRedirect)
                    {
                        Headers =
                        {
                            {
                                "Range",
                                string.Create(CultureInfo.InvariantCulture, $"bytes=0-{PartSize - (badRange ? 2 : 1)}")
                            },
                        },
                    };
                case 4:
                    request.Content!.Headers.ContentRange!.ToString()
                        .Should()
                        .Be(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"bytes {PartSize}-{PartSize + 2}/{PartSize + 3}"));
                    return Reply("""{"id":"drive-id","version":"7"}""");
                default:
                    request.RequestUri!.AbsolutePath.Should().EndWith("/drive-id");
                    (await request.Content!.ReadAsStringAsync(token)).Should().Be("""{"trashed":true}""");
                    return Reply("""{"id":"drive-id"}""");
            }
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new GoogleDriveStorage(http, TestAccessTokenAsync, "folder-1");
        await using var data = new MemoryStream(new byte[PartSize + 3]);
        var progress = new RecordingProgress();
        var request = new StorageWriteRequest("reports/q1.txt", "text/plain", data.Length);

        if (badRange)
        {
            Func<Task> upload = async () => await storage.WriteAsync(request, data, progress, Token);
            await upload.Should().ThrowExactlyAsync<InvalidDataException>();
            routes.Should().Equal("GET", "POST", "PUT");
            progress.Counts.Should().BeEmpty();
        }
        else
        {
            var receipt = await storage.WriteAsync(request, data, progress, Token);
            receipt.Should().Be(new StorageWriteReceipt("drive-id", "7"));
            await storage.DeleteAsync(receipt, Token);
            routes.Should().Equal("GET", "POST", "PUT", "PUT", "PATCH");
            progress.Counts.Should().Equal(PartSize, PartSize + 3);
        }
    }

    [Fact]
    public async Task StreamsAltMediaGetsMetadataSupportsRangesAndMapsErrorsAsync()
    {
        var payload = "google-drive-alt-media-content"u8.ToArray();
        using var handler = new Transport((
            request,
            _) =>
        {
            request.Method.Should().Be(HttpMethod.Get);
            request.Headers.Authorization!.Parameter.Should().Be("gd-token");

            if (request.RequestUri!.AbsolutePath.EndsWith("/missing", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.RequestUri.Query.Contains("fields=", StringComparison.Ordinal))
            {
                return Task.FromResult(
                    Reply(
                        """{"id":"file-1","name":"doc.txt","size":"30","mimeType":"text/plain","version":"3","modifiedTime":"2026-11-26T05:00:00Z"}"""));
            }

            request.RequestUri.Query.Should().Contain("alt=media").And.Contain("supportsAllDrives=true");

            if (request.Headers.TryGetValues("If-Match", out var ifMatch)
                && !string.Equals(ifMatch.Single(), "\"gd-etag\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
            }

            if (request.Headers.Range is { } range)
            {
                var item = range.Ranges.Single();
                var from = (int)item.From!.Value;
                var to = (int)(item.To ?? payload.Length - 1);
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[from..(to + 1)]),
                };
                partial.Headers.ETag = new EntityTagHeaderValue("\"gd-etag\"");
                partial.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
                return Task.FromResult(partial);
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            ok.Headers.ETag = new EntityTagHeaderValue("\"gd-etag\"");
            ok.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            return Task.FromResult(ok);
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var storage = new GoogleDriveStorage(http, _ => ValueTask.FromResult("gd-token"), "folder-1");

        var metadata = await storage.GetMetadataAsync("file-1", Token);
        metadata.StoreName.Should().Be("google-drive");
        metadata.ObjectKey.Should().Be("file-1");
        metadata.Length.Should().Be(30);
        metadata.ContentType.Should().Be("text/plain");
        metadata.Version.Should().Be("3");

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest("file-1"), Token))
        {
            full.Length.Should().Be(payload.Length);
            full.Version.Should().Be("\"gd-etag\"");
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var partial = await storage.OpenReadAsync(
                         new StorageReadRequest("file-1", new StorageByteRange(0, 5), "\"gd-etag\""),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 5, payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload[..6]);
        }

        Func<Task> missingAct = async () =>
        {
            await using var _ = await storage.OpenReadAsync(new StorageReadRequest("missing"), Token);
        };
        (await missingAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        Func<Task> stale = async () =>
        {
            await using var _ = await storage.OpenReadAsync(
                new StorageReadRequest("file-1", IfMatch: "\"stale\""),
                Token);
        };
        (await stale.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.PreconditionFailed);

        Func<Task> invalidId = async () => await storage.GetMetadataAsync("bad/id", Token);
        (await invalidId.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);
    }

    [Fact]
    public async Task RegistersViaDependencyInjectionAndResolvesReadAndWriteAsync()
    {
        var services = new ServiceCollection();
        services.AddStorageGoogleDrive(TestAccessTokenAsync, options => options.FolderId = "folder-123");
        services.AddStorageGoogleDrive(
            TestAccessTokenAsync,
            options =>
            {
                options.StoreName = "drive-backup";
                options.FolderId = "folder-999";
            });

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();

        var primary = resolver.ResolveRead(GoogleDriveStorageOptions.DefaultStoreName);
        primary.Should().BeOfType<GoogleDriveStorage>();
        primary.ProviderName.Should().Be(nameof(GoogleDrive));
        resolver.ResolveWrite("drive-backup").Should().BeOfType<GoogleDriveStorage>();
    }

    private static ValueTask<string> TestAccessTokenAsync(CancellationToken token) =>
        ValueTask.FromResult("test-token");

    private static HttpResponseMessage Reply(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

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

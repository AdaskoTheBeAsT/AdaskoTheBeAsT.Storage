using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Azure.Core.Pipeline;
using Azure.Storage.Files.Shares;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.AzureFiles.Test;

public sealed class AzureFilesStorageTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WritesRangesBeforeRenameReportsProgressAndDeletesFinalFileAsync()
    {
        var requests = new List<string>();
        using var handler = new Transport(async (
            request,
            token) =>
        {
            if (request.Method == HttpMethod.Put
                && request.RequestUri!.Query.Contains("comp=range", StringComparison.Ordinal))
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(token);
                requests.Add(request.Headers.GetValues("x-ms-range").Single());
                bytes.Should().HaveCount(requests.Count == 2 ? 4 * 1024 * 1024 : 3);
            }
            else if (request.Method == HttpMethod.Put
                     && request.RequestUri!.Query.Contains("comp=rename", StringComparison.Ordinal))
            {
                request.RequestUri.AbsolutePath.Should().Be("/share/incoming/reports/summary.txt");
                request.Headers.GetValues("x-ms-file-rename-replace-if-exists").Should().Equal("false");
                requests.Add("rename");
            }
            else
            {
                requests.Add(request.Method == HttpMethod.Delete ? "delete" : "create");
                if (request.Method == HttpMethod.Put)
                {
                    request.RequestUri!.AbsolutePath.Should().EndWith(".partial");
                }
            }

            var status = requests[^1] switch
            {
                "delete" => HttpStatusCode.Accepted,
                "rename" => HttpStatusCode.OK,
                _ => HttpStatusCode.Created,
            };
            return new HttpResponseMessage(status)
            {
                Headers =
                {
                    {
                        "ETag", "\"file-etag\""
                    },
                },
                Content = new ByteArrayContent([])
                {
                    Headers =
                    {
                        {
                            "Last-Modified", "Thu, 26 Nov 2026 05:00:00 GMT"
                        },
                    },
                },
            };
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var directory = new ShareDirectoryClient(
            new Uri("https://example.file.core.windows.net/share/incoming"),
            new ShareClientOptions
            {
                Transport = new HttpClientTransport(http),
            });
        var storage = new AzureFilesStorage(directory);
        await using var data = new MemoryStream(new byte[(4 * 1024 * 1024) + 3]);
        var progress = new RecordingProgress();

        var receipt = await storage.WriteAsync(
            new StorageWriteRequest("reports/summary.txt", "text/plain", data.Length),
            data,
            progress,
            Token);
        await storage.DeleteAsync(receipt, Token);

        receipt.Id.Should().Be("reports/summary.txt");
        receipt.Version.Should().Be("\"file-etag\"");
        requests.Should().Equal("create", "bytes=0-4194303", "bytes=4194304-4194306", "rename", "delete");
        progress.Counts.Should().Equal(4 * 1024 * 1024, (4 * 1024 * 1024) + 3);
    }

    [Fact]
    public async Task StreamsFullRangeGetsMetadataAndMapsErrorsToStorageExceptionAsync()
    {
        var payload = "abcdefghij"u8.ToArray();
        var statusOverride = (HttpStatusCode?)null;
        using var handler = new Transport((
            request,
            _) =>
        {
            if (statusOverride.HasValue)
            {
                return Task.FromResult(new HttpResponseMessage(statusOverride.Value));
            }

            if (request.Method == HttpMethod.Head)
            {
                var headContent = new ByteArrayContent([]);
                headContent.Headers.TryAddWithoutValidation("Content-Type", "text/plain");
                headContent.Headers.TryAddWithoutValidation(
                    "Content-Length",
                    payload.Length.ToString(CultureInfo.InvariantCulture));
                headContent.Headers.TryAddWithoutValidation("Last-Modified", "Thu, 26 Nov 2026 05:00:00 GMT");
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Headers =
                        {
                            {
                                "ETag", "\"file-etag\""
                            },
                        },
                        Content = headContent,
                    });
            }

            if (request.Headers.TryGetValues("x-ms-range", out var ranges))
            {
                ranges.Single().Should().Be("bytes=2-5");
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Headers =
                    {
                        {
                            "ETag", "\"file-etag\""
                        },
                    },
                    Content = new ByteArrayContent(payload[2..6])
                    {
                        Headers =
                        {
                            {
                                "Content-Type", "text/plain"
                            },
                            {
                                "Content-Range", "bytes 2-5/10"
                            },
                            {
                                "Last-Modified", "Thu, 26 Nov 2026 05:00:00 GMT"
                            },
                        },
                    },
                };
                return Task.FromResult(partial);
            }

            var okContent = new ByteArrayContent(payload);
            okContent.Headers.TryAddWithoutValidation("Content-Type", "text/plain");
            okContent.Headers.TryAddWithoutValidation(
                "Content-Length",
                payload.Length.ToString(CultureInfo.InvariantCulture));
            okContent.Headers.TryAddWithoutValidation("Last-Modified", "Thu, 26 Nov 2026 05:00:00 GMT");
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Headers =
                    {
                        {
                            "ETag", "\"file-etag\""
                        },
                    },
                    Content = okContent,
                });
        });
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var directory = new ShareDirectoryClient(
            new Uri("https://example.file.core.windows.net/share/incoming"),
            new ShareClientOptions
            {
                Transport = new HttpClientTransport(http),
            });
        var storage = new AzureFilesStorage(directory);

        var metadata = await storage.GetMetadataAsync("doc.txt", Token);
        metadata.StoreName.Should().Be("azure-files");
        metadata.ObjectKey.Should().Be("doc.txt");
        metadata.Length.Should().Be(10);
        metadata.ContentType.Should().Be("text/plain");
        metadata.Version.Should().Be("\"file-etag\"");

        await using (var full = await storage.OpenReadAsync(new StorageReadRequest("doc.txt"), Token))
        {
            full.Length.Should().Be(10);
            full.Version.Should().Be("\"file-etag\"");
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(payload);
        }

        await using (var range = await storage.OpenReadAsync(
                         new StorageReadRequest("doc.txt", Range: new StorageByteRange(2, 5), IfMatch: "\"file-etag\""),
                         Token))
        {
            range.ContentRange.Should().Be(new StorageContentRange(2, 5, 10));
            await using var ms = new MemoryStream();
            await range.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal("cdef"u8.ToArray());
        }

        Func<Task> mismatched = async () =>
        {
            await using var _ = await storage.OpenReadAsync(
                new StorageReadRequest("doc.txt", IfMatch: "\"wrong\""),
                Token);
        };
        (await mismatched.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);

        statusOverride = HttpStatusCode.NotFound;
        Func<Task> missing = async () =>
        {
            await using var _ = await storage.OpenReadAsync(new StorageReadRequest("doc.txt"), Token);
        };
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        statusOverride = HttpStatusCode.RequestedRangeNotSatisfiable;
        Func<Task> outOfRange = async () =>
        {
            await using var _ = await storage.OpenReadAsync(
                new StorageReadRequest("doc.txt", new StorageByteRange(99, 100)),
                Token);
        };
        (await outOfRange.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.RangeNotSatisfiable);
    }

    [Fact]
    public async Task RejectsInvalidObjectKeyAndRegistersViaDependencyInjectionAsync()
    {
        var directory = new ShareDirectoryClient(new Uri("https://example.file.core.windows.net/share/incoming"));
        var services = new ServiceCollection();
        services.AddStorageAzureFiles(directory);
        services.AddStorageAzureFiles(_ => directory, options => options.StoreName = "smb-archive");

        await using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();

        var defaultStore = resolver.ResolveRead(AzureFilesStorageOptions.DefaultStoreName);
        defaultStore.Should().BeOfType<AzureFilesStorage>();
        defaultStore.ProviderName.Should().Be(nameof(AzureFiles));
        resolver.ResolveWrite("smb-archive").Should().BeOfType<AzureFilesStorage>();

        Func<Task> invalid = async () => await defaultStore.GetMetadataAsync("../escape.txt", Token);
        (await invalid.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidObjectKey);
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

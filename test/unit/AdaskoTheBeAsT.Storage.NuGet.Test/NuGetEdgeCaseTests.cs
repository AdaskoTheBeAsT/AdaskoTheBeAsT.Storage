using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.NuGet.Test;

public sealed class NuGetEdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NuGetAuthenticationCoversAllFactoryMethodsAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://feed.example.com/v3/index.json");

        await NuGetAuthentication.ApiKey("key-1")(req, Token);
        req.Headers.GetValues("X-NuGet-ApiKey").Should().ContainSingle().Which.Should().Be("key-1");

        await NuGetAuthentication.ApiKey(_ => ValueTask.FromResult("key-2"))(req, Token);
        req.Headers.GetValues("X-NuGet-ApiKey").Should().ContainSingle().Which.Should().Be("key-2");

        await NuGetAuthentication.Bearer("tok-1")(req, Token);
        req.Headers.Authorization!.Scheme.Should().Be("Bearer");
        req.Headers.Authorization.Parameter.Should().Be("tok-1");

        await NuGetAuthentication.Bearer(_ => ValueTask.FromResult("tok-2"))(req, Token);
        req.Headers.Authorization.Parameter.Should().Be("tok-2");

        await NuGetAuthentication.Basic("alice", "secret")(req, Token);
        req.Headers.Authorization.Scheme.Should().Be("Basic");

        var combined = NuGetAuthentication.Combine(
            NuGetAuthentication.ApiKey("comb-key"),
            NuGetAuthentication.Bearer("comb-tok"));
        await combined(req, Token);
        req.Headers.GetValues("X-NuGet-ApiKey").Should().ContainSingle().Which.Should().Be("comb-key");
        req.Headers.Authorization.Parameter.Should().Be("comb-tok");
    }

    [Fact]
    public async Task ServiceCollectionExtensionsRegisterAllThreeOverloadsAsync()
    {
        var services = new ServiceCollection();
        services.AddStorageNuGet(
            new NuGetStorageOptions
            {
                StoreName = "ng-1",
                PublishEndpointUri = new Uri("https://feed.example.com/api/v2/package"),
            });
        services.AddStorageNuGet(_ => new NuGetStorageOptions
        {
            StoreName = "ng-2",
            PublishEndpointUri = new Uri("https://feed.example.com/api/v2/package"),
        });
        services.AddStorageNuGet(
            _ => new NuGetStorageOptions
            {
                StoreName = "ng-3",
                PublishEndpointUri = new Uri("https://feed.example.com/api/v2/package"),
            },
            httpClientName: "custom-ng");

#pragma warning disable IDISP014 // Isolated test HttpClient for DI registration.
        using var customHttp = new HttpClient();
#pragma warning restore IDISP014
        services.AddSingleton(customHttp);
        services.AddStorageNuGet(
            static sp => sp.GetRequiredService<HttpClient>(),
            _ => new NuGetStorageOptions
            {
                StoreName = "ng-4",
                PublishEndpointUri = new Uri("https://feed.example.com/api/v2/package"),
            });

        await using var sp = services.BuildServiceProvider();
        var resolver = sp.GetRequiredService<IStorageStoreResolver>();
        resolver.Resolve("ng-1").Should().BeOfType<NuGetStorage>();
        resolver.Resolve("ng-2").Should().BeOfType<NuGetStorage>();
        resolver.Resolve("ng-3").Should().BeOfType<NuGetStorage>();
        resolver.Resolve("ng-4").Should().BeOfType<NuGetStorage>();
    }

    [Fact]
    public async Task WrapContentByteRangeAndNetworkErrorsWorkAsync()
    {
        byte[]? uploadedNupkg = null;
        var failNetwork = false;
        using var handler = new StubHandler((
            req,
            body) =>
        {
            if (failNetwork)
            {
                throw new HttpRequestException("offline");
            }

            if (req.Method == HttpMethod.Put)
            {
                uploadedNupkg = body;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Get)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(uploadedNupkg!),
                };
                resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"etag-1\"");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
#pragma warning disable IDISP014
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        using var storage = new NuGetStorage(
            http,
            new NuGetStorageOptions
            {
                StoreName = "wrap-ng",
                PublishEndpointUri = new Uri("https://feed.example.com/api/v2/package"),
                PackageBaseAddressUri = new Uri("https://feed.example.com/v3-flatcontainer/"),
                PackageMode = NuGetPackageMode.WrapContent,
                PackageIdPrefix = "Acme.Wrap",
            });

        var payload = "0123456789ABCDEFGHIJ"u8.ToArray();
        StorageWriteReceipt receipt;
        await using (var src = new MemoryStream(payload))
        {
            receipt = await storage.WriteAsync(
                new StorageWriteRequest("folder/data.bin", "application/octet-stream", payload.Length),
                src,
                Token);
        }

        // Byte range read on wrapped content
        await using (var rangeRes = await storage.OpenReadAsync(
                         new StorageReadRequest(receipt.Id, new StorageByteRange(5, 11)),
                         Token))
        {
            rangeRes.IsPartial.Should().BeTrue();
            rangeRes.ContentRange.Should().Be(new StorageContentRange(5, 11, payload.Length));
            using var sr = new StreamReader(rangeRes.Content, Encoding.UTF8);
            (await sr.ReadToEndAsync(Token)).Should().Be("56789AB");
        }

        // Invalid wrapped key (trailing dot -> invalid NuGet package ID)
        await using (var src = new MemoryStream([1]))
        {
            var badWrapKey = async () => await storage.WriteAsync(
                new StorageWriteRequest("bad.", "application/octet-stream", 1),
                src,
                Token);
            (await badWrapKey.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.InvalidObjectKey);
        }

        // Network failure -> StorageError.Unavailable
        failNetwork = true;
        var netFail = async () => await storage.OpenReadAsync(new StorageReadRequest(receipt.Id), Token);
        (await netFail.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);
    }

    [Fact]
    public async Task InvalidNupkgManifestsReceiptKeysAndServiceIndexErrorsAreMappedAsync()
    {
        var serviceIndexBody = "{\"noResources\":true}";
        using var handler = new StubHandler((
            req,
            _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("index.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(serviceIndexBody, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
#pragma warning disable IDISP014
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        using var storage = new NuGetStorage(
            http,
            new NuGetStorageOptions
            {
                StoreName = "native-ng",
                PublishEndpointUri = new Uri("https://feed.example.com/api/v2/package"),
                PackageBaseAddressUri = new Uri("https://feed.example.com/v3-flatcontainer/"),
                PackageMode = NuGetPackageMode.NativeNupkg,
            });

        // ParseReceiptId invalid formats
        foreach (var badId in new[]
                 {
                     "   ",
                     "onlyone",
                     "a/b/c",
                     "bad..id/1.0.0",
                     "Good.Id/1..0",
                     "Good.Id/1.0$bad",
                 })
        {
            var act = async () => await storage.DeleteAsync(new StorageWriteReceipt(badId), Token);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidObjectKey);
        }

        // Invalid nupkg archives: no nuspec, multiple nuspecs, empty nuspec, missing <metadata>, bad id/version in nuspec
        var noNuspec = BuildZip(("readme.txt", "hi"));
        var twoNuspecs = BuildZip(("a.nuspec", "<package/>"), ("b.nuspec", "<package/>"));
        var emptyNuspec = BuildZip(("a.nuspec", string.Empty));
        var noMetadata = BuildZip(("a.nuspec", "<package></package>"));
        foreach (var badZip in new[]
                 {
                     noNuspec,
                     twoNuspecs,
                     emptyNuspec,
                     noMetadata,
                 })
        {
            await using var ms = new MemoryStream(badZip);
            var act = async () => await storage.WriteAsync(
                new StorageWriteRequest("pkg.nupkg", "application/octet-stream", badZip.Length),
                ms,
                Token);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidRequest);
        }

        // Service index missing resources array -> IoFailure
        using var badIndexStore = new NuGetStorage(
            http,
            new NuGetStorageOptions
            {
                StoreName = "idx-bad",
                ServiceIndexUri = new Uri("https://feed.example.com/v3/index.json"),
            });
        var badIdxAct = async () => await badIndexStore.GetMetadataAsync("Acme.Pkg/1.0.0", Token);
        (await badIdxAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);

        // Service index with skipped non-object / blank entries alongside valid resource
        serviceIndexBody = """
                           {
                             "resources": [
                               123,
                               { "@id": "", "@type": "PackageBaseAddress/3.0.0" },
                               { "@id": "https://feed.example.com/v3-flatcontainer/", "@type": "PackageBaseAddress/3.0.0" }
                             ]
                           }
                           """;
        using var mixedIndexStore = new NuGetStorage(
            http,
            new NuGetStorageOptions
            {
                StoreName = "idx-mixed",
                ServiceIndexUri = new Uri("https://feed.example.com/v3/index.json"),
            });
        var meta = await mixedIndexStore.GetMetadataAsync("Acme.Pkg/1.0.0", Token);
        meta.ObjectKey.Should().Be("Acme.Pkg/1.0.0");
    }

    private static byte[] BuildZip(params (string Name, string Content)[] entries)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), utf8NoBom);
                writer.Write(content);
            }
        }

        return ms.ToArray();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, byte[], HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var targetContent = request.Content is MultipartFormDataContent multipart
                ? multipart.First()
                : request.Content;
            var body = targetContent is null
                ? []
                : await targetContent.ReadAsByteArrayAsync(cancellationToken);

            return responder?.Invoke(request, body) ?? throw new InvalidOperationException("No responder configured.");
        }
    }
}

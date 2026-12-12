using System;
using System.Collections.Generic;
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

public sealed class NuGetStorageTests
{
    [Fact]
    public void OptionsValidationRequiresEndpointsHttpsAndValidAuth()
    {
        using var handler = new StubHandler((
            _,
            _) => new HttpResponseMessage(HttpStatusCode.OK));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var missingEndpoint = () => new NuGetStorage(http, new NuGetStorageOptions());
        missingEndpoint.Should().Throw<ArgumentException>();

        var insecureHttp = () => new NuGetStorage(
            http,
            new NuGetStorageOptions
            {
                ServiceIndexUri = new Uri("http://feed.example.com/v3/index.json"),
            });
        insecureHttp.Should().Throw<ArgumentException>().WithMessage("*HTTPS*");

        var badPrefix = () => new NuGetStorage(
            http,
            new NuGetStorageOptions
            {
                PublishEndpointUri = new Uri("https://feed.example.com/api/v2/package"),
                PackageMode = NuGetPackageMode.WrapContent,
                PackageIdPrefix = "Bad/Prefix",
            });
        badPrefix.Should().Throw<ArgumentException>();

        var badKey = () => NuGetAuthentication.ApiKey("line1\r\nline2");
        badKey.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task NativeNupkgDiscoversServiceIndexWritesGetsMetadataReadsAndDeletesAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var nupkgBytes = BuildSampleNupkg("Acme.SamplePkg", "2.1.0");
        byte[]? uploadedBody = null;
        string? seenApiKey = null;
        string? seenAuth = null;
        Uri? seenDeleteUri = null;

        using var handler = new StubHandler((
            req,
            body) =>
        {
            if (req.Method == HttpMethod.Get
                && string.Equals(req.RequestUri!.AbsolutePath, "/v3/index.json", StringComparison.Ordinal))
            {
                const string indexJson = """
                                         {
                                           "version": "3.0.0",
                                           "resources": [
                                             { "@id": "https://feed.example.com/api/v2/package", "@type": "PackagePublish/2.0.0" },
                                             { "@id": "https://feed.example.com/v3-flatcontainer/", "@type": "PackageBaseAddress/3.0.0" }
                                           ]
                                         }
                                         """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(indexJson, Encoding.UTF8, "application/json"),
                };
            }

            if (req.Method == HttpMethod.Put
                && string.Equals(req.RequestUri!.AbsolutePath, "/api/v2/package", StringComparison.Ordinal))
            {
                seenApiKey = req.Headers.TryGetValues("X-NuGet-ApiKey", out var k) ? k.FirstOrDefault() : null;
                seenAuth = req.Headers.Authorization?.ToString();
                uploadedBody = body;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Head
                && string.Equals(
                    req.RequestUri!.AbsolutePath,
                    "/v3-flatcontainer/acme.samplepkg/2.1.0/acme.samplepkg.2.1.0.nupkg",
                    StringComparison.Ordinal))
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
                head.Content.Headers.ContentLength = nupkgBytes.Length;
                return head;
            }

            if (req.Method == HttpMethod.Get
                && string.Equals(
                    req.RequestUri!.AbsolutePath,
                    "/v3-flatcontainer/acme.samplepkg/2.1.0/acme.samplepkg.2.1.0.nupkg",
                    StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(nupkgBytes),
                };
            }

            if (req.Method == HttpMethod.Delete)
            {
                seenDeleteUri = req.RequestUri;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014
        using var storage = new NuGetStorage(
            http,
            new NuGetStorageOptions
            {
                ServiceIndexUri = new Uri("https://feed.example.com/v3/index.json"),
                PackageMode = NuGetPackageMode.NativeNupkg,
                AuthenticateAsync = NuGetAuthentication.Combine(
                    NuGetAuthentication.ApiKey("nuget-key-42"),
                    NuGetAuthentication.Bearer("oauth-tok")),
            });

        storage.StoreName.Should().Be("nuget");
        storage.ProviderName.Should().Be(nameof(NuGet));

        var key = Guid.NewGuid().ToString("N");
        var progressValues = new List<long>();
        await using var src = new MemoryStream(nupkgBytes, writable: false);
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(key, "application/zip", nupkgBytes.Length),
            src,
            new SyncProgress<long>(progressValues.Add),
            token);

        receipt.Id.Should().Be("Acme.SamplePkg/2.1.0");
        receipt.Version.Should().Be("2.1.0");
        seenApiKey.Should().Be("nuget-key-42");
        seenAuth.Should().Be("Bearer oauth-tok");
        uploadedBody.Should().NotBeNull();
        progressValues.Should().NotBeEmpty();
        progressValues[^1].Should().Be(nupkgBytes.Length);

        var metadata = await storage.GetMetadataAsync(receipt.Id, token);
        metadata.Length.Should().Be(nupkgBytes.Length);
        metadata.Version.Should().Be("2.1.0");

        await using (var download = await storage.OpenReadAsync(new StorageReadRequest(receipt.Id), token))
        {
            download.Version.Should().Be("2.1.0");
            await using var ms = new MemoryStream();
            await download.Content.CopyToAsync(ms, token);
            ms.ToArray().Should().Equal(nupkgBytes);
        }

        await storage.DeleteAsync(receipt, token);
        seenDeleteUri.Should().NotBeNull();
        seenDeleteUri.AbsolutePath.Should().Be("/api/v2/package/acme.samplepkg/2.1.0");
    }

    [Fact]
    public async Task NativeNupkgRejectsNonNupkgPayloadWithInvalidRequestAsync()
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new StubHandler((
            _,
            _) => new HttpResponseMessage(HttpStatusCode.Created));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014
        using var storage = new NuGetStorage(
            http,
            new NuGetStorageOptions
            {
                PublishEndpointUri = new Uri("https://feed.example.com/api/v2/package"),
                PackageMode = NuGetPackageMode.NativeNupkg,
            });

        var notZip = "%PDF-1.7\nnot a zip\n"u8.ToArray();
        await using var src = new MemoryStream(notZip, writable: false);
        var act = async () => await storage.WriteAsync(
            new StorageWriteRequest(Guid.NewGuid().ToString("N"), "application/pdf", notZip.Length),
            src,
            token);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidRequest);
    }

    [Fact]
    public void AddStorageNuGetRegistersAndResolvesStore()
    {
        var services = new ServiceCollection();
        services.AddStorageNuGet(
            new NuGetStorageOptions
            {
                StoreName = "feed",
                ServiceIndexUri = new Uri("https://feed.example.com/v3/index.json"),
                AuthenticateAsync = NuGetAuthentication.ApiKey("ak"),
            });

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions
            {
                ValidateScopes = true,
            });
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        var read = resolver.ResolveRead("feed");
        var write = resolver.ResolveWrite("feed");

        read.Should().BeOfType<NuGetStorage>();
        write.Should().BeSameAs(read);
        read.StoreName.Should().Be("feed");
        read.ProviderName.Should().Be(nameof(NuGet));
    }

    private static byte[] BuildSampleNupkg(
        string id,
        string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var nuspec = zip.CreateEntry($"{id}.nuspec");
            using (var writer = new StreamWriter(nuspec.Open(), Encoding.UTF8))
            {
                writer.Write(
                    $"""
                     <?xml version="1.0" encoding="utf-8"?>
                     <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                       <metadata>
                         <id>{id}</id>
                         <version>{version}</version>
                         <authors>UnitTest</authors>
                         <description>Test package</description>
                       </metadata>
                     </package>
                     """);
            }

            var content = zip.CreateEntry("lib/net10.0/sample.txt");
            using (var writer = new StreamWriter(content.Open(), Encoding.UTF8))
            {
                writer.Write("hello-nuget");
            }
        }

        return ms.ToArray();
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport?.Invoke(value);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, byte[]?, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            byte[]? body = null;
            if (request.Content is not null)
            {
                body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }

            return handler.Invoke(request, body);
        }
    }
}

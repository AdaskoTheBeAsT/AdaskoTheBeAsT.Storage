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
using AdaskoTheBeAsT.Storage.IntegrationTest.Shared;
using AwesomeAssertions;
using Reqnroll;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace AdaskoTheBeAsT.Storage.NuGet.IntegrationTest;

[Binding]
public sealed class NuGetStorageSteps : IDisposable
{
    private WireMockServer? _server;
    private WireMockForwardingHandler? _handler;
    private HttpClient? _httpClient;
    private NuGetStorage? _storage;
    private byte[] _payload = [];
    private StorageWriteReceipt? _receipt;
    private List<long> _progress = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a NuGet V3 WireMock server configured for native nupkg round-trip")]
    public void GivenNativeNupkgServer()
    {
        _server = WireMockServer.Start();
        _payload = BuildSampleNupkg("Acme.Widget", "3.2.1");

        const string indexJson = """
                                 {
                                   "version": "3.0.0",
                                   "resources": [
                                     { "@id": "https://feed.example.test/api/v2/package", "@type": "PackagePublish/2.0.0" },
                                     { "@id": "https://feed.example.test/v3-flatcontainer/", "@type": "PackageBaseAddress/3.0.0" }
                                   ]
                                 }
                                 """;

        _server.Given(
                Request.Create()
                    .WithPath("/v3/index.json")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "feed.example.test")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.OK)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(indexJson));

        _server.Given(
                Request.Create()
                    .WithPath("/api/v2/package")
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "feed.example.test")
                    .WithHeader("X-NuGet-ApiKey", "integ-api-key")
                    .UsingPut())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.Created));

        const string flatPath = "/v3-flatcontainer/acme.widget/3.2.1/acme.widget.3.2.1.nupkg";

        _server.Given(
                Request.Create()
                    .WithPath(flatPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "feed.example.test")
                    .UsingHead())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.OK)
                    .WithHeader(
                        "Content-Length",
                        _payload.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .WithHeader("Content-Type", "application/zip"));

        _server.Given(
                Request.Create()
                    .WithPath(flatPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "feed.example.test")
                    .WithHeader("Range", "bytes=0-15")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.PartialContent)
                    .WithHeader("Content-Range", $"bytes 0-15/{_payload.Length}")
                    .WithBody(_payload[..16]));

        _server.Given(
                Request.Create()
                    .WithPath(flatPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "feed.example.test")
                    .UsingGet())
            .AtPriority(10)
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.OK)
                    .WithHeader(
                        "Content-Length",
                        _payload.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .WithBody(_payload));

        _server.Given(
                Request.Create()
                    .WithPath("/api/v2/package/acme.widget/3.2.1")
                    .WithHeader("X-NuGet-ApiKey", "integ-api-key")
                    .UsingDelete())
            .InScenario("nuget-delete")
            .WillSetStateTo("deleted")
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NoContent));

        _server.Given(
                Request.Create()
                    .WithPath("/api/v2/package/acme.widget/3.2.1")
                    .UsingDelete())
            .InScenario("nuget-delete")
            .WhenStateIs("deleted")
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NotFound));

        InitializeStorage(
            new NuGetStorageOptions
            {
                ServiceIndexUri = new Uri("https://feed.example.test/v3/index.json"),
                PackageMode = NuGetPackageMode.NativeNupkg,
                AuthenticateAsync = NuGetAuthentication.ApiKey("integ-api-key"),
            });
    }

    [Given("a NuGet WireMock server configured for WrapContent round-trip")]
    public void GivenWrapContentServer()
    {
        _server = WireMockServer.Start();
        _payload = "Raw binary payload wrapped inside a NuGet package 0123456789"u8.ToArray();

        _server.Given(
                Request.Create()
                    .WithPath("/api/v2/package")
                    .UsingPut())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.Created));

        InitializeStorage(
            new NuGetStorageOptions
            {
                PublishEndpointUri = new Uri("https://feed.example.test/api/v2/package"),
                PackageBaseAddressUri = new Uri("https://feed.example.test/v3-flatcontainer/"),
                PackageMode = NuGetPackageMode.WrapContent,
                PackageIdPrefix = "Integ.Blob",
                WrappedPackageVersion = "1.0.0",
                AuthenticateAsync = NuGetAuthentication.ApiKey("integ-api-key"),
            });
    }

    [Given("a NuGet WireMock server that returns Conflict on push")]
    public void GivenConflictServer()
    {
        _server = WireMockServer.Start();
        _payload = BuildSampleNupkg("Acme.Dup", "1.0.0");

        _server.Given(
                Request.Create()
                    .WithPath("/api/v2/package")
                    .UsingPut())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.Conflict));

        InitializeStorage(
            new NuGetStorageOptions
            {
                PublishEndpointUri = new Uri("https://feed.example.test/api/v2/package"),
                PackageMode = NuGetPackageMode.NativeNupkg,
            });
    }

    [When("I push a native nupkg {string} version {string} to NuGet storage")]
    public async Task WhenPushNativeNupkgAsync(
        string id,
        string version)
    {
        id.Should().NotBeNullOrWhiteSpace();
        version.Should().NotBeNullOrWhiteSpace();
        _progress = [];
        await using var source = new MemoryStream(_payload, writable: false);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(Guid.NewGuid().ToString("N"), "application/zip", _payload.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [When("I write raw bytes to NuGet storage in WrapContent mode")]
    public async Task WhenWriteRawBytesWrappedAsync()
    {
        await using var source = new MemoryStream(_payload, writable: false);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest("reports/raw.txt", "text/plain", _payload.Length),
            source,
            Token);

        // Extract the multipart .nupkg body captured by WireMock and serve it back from flatcontainer
        var putReq = _server!.LogEntries
            .Single(e => string.Equals(e.RequestMessage!.Method, "PUT", StringComparison.OrdinalIgnoreCase))
            .RequestMessage!;
        var rawBody = putReq.BodyAsBytes!;
        var zipStart = FindZipSignature(rawBody);
        zipStart.Should().BeGreaterThanOrEqualTo(0);

        // Locate end of ZIP (boundary starts with "\r\n--")
        var nupkgBytes = ExtractZipFromMultipart(rawBody, zipStart);
        var parts = _receipt.Id.Split('/');
        var pkgIdLower = parts[0].ToLowerInvariant();
        var verLower = parts[1].ToLowerInvariant();
        var flatPath = $"/v3-flatcontainer/{pkgIdLower}/{verLower}/{pkgIdLower}.{verLower}.nupkg";

        _server.Given(
                Request.Create()
                    .WithPath(flatPath)
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.OK)
                    .WithBody(nupkgBytes));
    }

    [Then("the NuGet receipt has id {string} and version {string}")]
    public void ThenReceiptMatches(
        string id,
        string version)
    {
        _receipt.Should().NotBeNull();
        _receipt.Id.Should().Be(id);
        _receipt.Version.Should().Be(version);
        _progress.Should().NotBeEmpty();
        _progress[^1].Should().Be(_payload.Length);
    }

    [Then("NuGet metadata full read and byte-range read match the pushed nupkg")]
    public async Task ThenMetadataAndReadsMatchAsync()
    {
        var metadata = await _storage!.GetMetadataAsync(_receipt!.Id, Token);
        metadata.Length.Should().Be(_payload.Length);
        metadata.Version.Should().Be("3.2.1");

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(_receipt.Id), Token))
        {
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(_receipt.Id, new StorageByteRange(0, 15)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 15, _payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload[..16]);
        }
    }

    [Then("deleting the NuGet receipt twice is idempotent")]
    public async Task ThenDeletingTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        var deletes = _server!.LogEntries
            .Where(e => string.Equals(e.RequestMessage!.Method, "DELETE", StringComparison.OrdinalIgnoreCase))
            .ToList();
        deletes.Should().HaveCount(2);
    }

    [Then("reading back the wrapped NuGet receipt returns the original raw bytes")]
    public async Task ThenWrappedReadReturnsOriginalBytesAsync()
    {
        await using var result = await _storage!.OpenReadAsync(new StorageReadRequest(_receipt!.Id), Token);
        await using var ms = new MemoryStream();
        await result.Content.CopyToAsync(ms, Token);
        ms.ToArray().Should().Equal(_payload);
    }

    [Then("pushing a package to NuGet storage fails with AlreadyExists")]
    public async Task ThenPushConflictMapsAlreadyExistsAsync()
    {
        await using var source = new MemoryStream(_payload, writable: false);
        var act = async () => await _storage!.WriteAsync(
            new StorageWriteRequest(Guid.NewGuid().ToString("N"), "application/zip", _payload.Length),
            source,
            Token);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);
    }

    public void Dispose()
    {
        _storage?.Dispose();
        _httpClient?.Dispose();
        _handler?.Dispose();
        _server?.Dispose();
    }

    private static int FindZipSignature(byte[] data)
    {
        for (var i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == 0x50
                && data[i + 1] == 0x4B
                && data[i + 2] == 0x03
                && data[i + 3] == 0x04)
            {
                return i;
            }
        }

        return -1;
    }

    private static byte[] ExtractZipFromMultipart(
        byte[] body,
        int zipStart)
    {
        // Locate End of Central Directory (PK\x05\x06) from the end and compute exact ZIP end.
        for (var i = body.Length - 22; i >= zipStart; i--)
        {
            if (body[i] == 0x50
                && body[i + 1] == 0x4B
                && body[i + 2] == 0x05
                && body[i + 3] == 0x06)
            {
                var commentLength = body[i + 20] | (body[i + 21] << 8);
                var zipEnd = i + 22 + commentLength;
                return body[zipStart..zipEnd];
            }
        }

        return body[zipStart..];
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
                         <authors>IntegTest</authors>
                         <description>Integration test package</description>
                       </metadata>
                     </package>
                     """);
            }

            var content = zip.CreateEntry("lib/net10.0/sample.txt");
            using (var writer = new StreamWriter(content.Open(), Encoding.UTF8))
            {
                writer.Write("hello-nuget-integration");
            }
        }

        return ms.ToArray();
    }

    private void InitializeStorage(NuGetStorageOptions options)
    {
        _storage?.Dispose();
        _httpClient?.Dispose();
        _handler?.Dispose();
        _handler = new WireMockForwardingHandler(new Uri(_server!.Url!));
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(_handler);
#pragma warning restore IDISP014
        _storage = new NuGetStorage(_httpClient, options);
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        public void Report(long value) => onReport?.Invoke(value);
    }
}

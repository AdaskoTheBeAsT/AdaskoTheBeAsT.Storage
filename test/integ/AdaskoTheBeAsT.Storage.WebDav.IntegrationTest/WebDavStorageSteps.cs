using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AdaskoTheBeAsT.Storage.IntegrationTest.Shared;
using AwesomeAssertions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Reqnroll;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace AdaskoTheBeAsT.Storage.WebDav.IntegrationTest;

[Binding]
public sealed class WebDavStorageSteps : IAsyncDisposable
{
    private WireMockServer? _server;
    private WireMockForwardingHandler? _handler;
    private HttpClient? _httpClient;
    private IContainer? _container;
    private WebDavStorage? _storage;
    private byte[] _payload = [];
    private StorageWriteReceipt? _receipt;
    private List<long> _progress = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a WebDAV WireMock server configured for upload metadata range download and delete")]
    public void GivenWebDavRoundTripServer()
    {
        _server = WireMockServer.Start();
        _payload = new byte[4096];
        Random.Shared.NextBytes(_payload);

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/dav/*"))
                    .UsingMethod("MKCOL"))
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.Created));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/dav/incoming/docs/2026/*.partial"))
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "dav.example.test")
                    .UsingPut())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.Created));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/dav/incoming/docs/2026/*.partial"))
                    .WithHeader("Destination", "https://dav.example.test/dav/incoming/docs/2026/sample.bin")
                    .WithHeader("Overwrite", "F")
                    .UsingMethod("MOVE"))
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.Created)
                    .WithHeader("ETag", "\"dav-etag-1\""));

        const string targetPath = "/dav/incoming/docs/2026/sample.bin";

        _server.Given(
                Request.Create()
                    .WithPath(targetPath)
                    .UsingHead())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.OK)
                    .WithHeader("ETag", "\"dav-etag-1\"")
                    .WithHeader(
                        "Content-Length",
                        _payload.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .WithHeader("Content-Type", "application/octet-stream"));

        _server.Given(
                Request.Create()
                    .WithPath(targetPath)
                    .WithHeader("Range", "bytes=100-599")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.PartialContent)
                    .WithHeader("ETag", "\"dav-etag-1\"")
                    .WithHeader("Content-Range", $"bytes 100-599/{_payload.Length}")
                    .WithBody(_payload[100..600]));

        _server.Given(
                Request.Create()
                    .WithPath(targetPath)
                    .UsingGet())
            .AtPriority(10)
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.OK)
                    .WithHeader("ETag", "\"dav-etag-1\"")
                    .WithBody(_payload));

        _server.Given(
                Request.Create()
                    .WithPath(targetPath)
                    .WithHeader("If-Match", "\"dav-etag-1\"")
                    .UsingDelete())
            .InScenario("webdav-delete")
            .WillSetStateTo("deleted")
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NoContent));

        _server.Given(
                Request.Create()
                    .WithPath(targetPath)
                    .UsingDelete())
            .InScenario("webdav-delete")
            .WhenStateIs("deleted")
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NotFound));

        _httpClient?.Dispose();
        _handler?.Dispose();
        _handler = new WireMockForwardingHandler(new Uri(_server.Url!));
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(_handler);
#pragma warning restore IDISP014
        _storage = new WebDavStorage(
            _httpClient,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://dav.example.test/dav"),
                Directory = "incoming",
                EnsureDirectoryExists = true,
                AuthenticateAsync = WebDavAuthentication.Basic("uploader", "pass123"),
            });
    }

    [Given("a WebDAV WireMock server where MOVE returns PreconditionFailed")]
    public void GivenWebDavConflictServer()
    {
        _server = WireMockServer.Start();
        _payload = "collision-test"u8.ToArray();

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/dav/*.partial"))
                    .UsingPut())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.Created));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/dav/*.partial"))
                    .UsingMethod("MOVE"))
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.PreconditionFailed));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/dav/*.partial"))
                    .UsingDelete())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NoContent));

        _httpClient?.Dispose();
        _handler?.Dispose();
        _handler = new WireMockForwardingHandler(new Uri(_server.Url!));
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(_handler);
#pragma warning restore IDISP014
        _storage = new WebDavStorage(
            _httpClient,
            new WebDavStorageOptions
            {
                BaseUri = new Uri("https://dav.example.test/dav/"),
            });
    }

    [Given("a running WebDAV container")]
    public async Task GivenRunningWebDavContainerAsync()
    {
        _payload = new byte[4096];
        Random.Shared.NextBytes(_payload);

        _container = new ContainerBuilder("bytemark/webdav:latest")
            .WithEnvironment("AUTH_TYPE", "Basic")
            .WithEnvironment("USERNAME", "uploader")
            .WithEnvironment("PASSWORD", "webdav-test-pass")
            .WithPortBinding(80, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(80))
            .Build();

        await _container.StartAsync(Token);

        var port = _container.GetMappedPublicPort(80);
        _httpClient?.Dispose();
#pragma warning disable IDISP014 // Per-scenario test HttpClient scoped to ephemeral test container.
        _httpClient = new HttpClient();
#pragma warning restore IDISP014
        _storage = new WebDavStorage(
            _httpClient,
            new WebDavStorageOptions
            {
                BaseUri = new Uri($"http://{_container.Hostname}:{port}/"),
                AllowInsecureHttp = true,
                EnsureDirectoryExists = true,
                AuthenticateAsync = WebDavAuthentication.Basic("uploader", "webdav-test-pass"),
            });
    }

    [When("I write a payload to WebDAV key {string}")]
    public async Task WhenWritePayloadAsync(string key)
    {
        _progress = [];
        await using var source = new MemoryStream(_payload, writable: false);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(key, "application/octet-stream", _payload.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [Then("the WebDAV receipt has ETag {string} and progress reached completion")]
    public void ThenReceiptAndProgressMatch(string etag)
    {
        _receipt.Should().NotBeNull();
        _receipt.Version.Should().Be($"\"{etag}\"");
        _progress.Should().NotBeEmpty();
        _progress[^1].Should().Be(_payload.Length);
    }

    [Then("WebDAV metadata full read and byte-range read match the uploaded payload")]
    public async Task ThenMetadataAndReadsMatchAsync()
    {
        var metadata = await _storage!.GetMetadataAsync(_receipt!.Id, Token);
        metadata.Length.Should().Be(_payload.Length);

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(_receipt.Id), Token))
        {
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(_receipt.Id, new StorageByteRange(100, 599)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(100, 599, _payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload[100..600]);
        }
    }

    [Then("deleting the WebDAV receipt twice is idempotent")]
    public async Task ThenDeletingTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        if (_server is not null)
        {
            var deletes = _server.LogEntries
                .Where(e => string.Equals(e.RequestMessage!.Method, "DELETE", StringComparison.OrdinalIgnoreCase))
                .ToList();
            deletes.Should().HaveCount(2);
        }
    }

    [Then("writing to WebDAV fails with AlreadyExists and deletes the partial object")]
    public async Task ThenMoveConflictCleansUpPartialAsync()
    {
        await using var source = new MemoryStream(_payload, writable: false);
        var act = async () => await _storage!.WriteAsync(
            new StorageWriteRequest("dup.bin", "application/octet-stream", _payload.Length),
            source,
            Token);

        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);

        var deletes = _server!.LogEntries
            .Where(e => string.Equals(e.RequestMessage!.Method, "DELETE", StringComparison.OrdinalIgnoreCase))
            .ToList();
        deletes.Should().ContainSingle();
        deletes[0].RequestMessage!.Path.Should().EndWith(".partial");
    }

    public async ValueTask DisposeAsync()
    {
        _httpClient?.Dispose();
        _handler?.Dispose();
        _server?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        public void Report(long value) => onReport?.Invoke(value);
    }
}

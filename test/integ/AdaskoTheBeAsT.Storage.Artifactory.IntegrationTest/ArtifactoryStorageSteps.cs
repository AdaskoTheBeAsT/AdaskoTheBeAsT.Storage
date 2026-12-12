using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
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

namespace AdaskoTheBeAsT.Storage.Artifactory.IntegrationTest;

[Binding]
public sealed class ArtifactoryStorageSteps : IDisposable
{
    private static readonly byte[] SamplePdf =
        "%PDF-1.7\nArtifactory integration payload bytes 0123456789\n"u8.ToArray();

    private WireMockServer? _server;
    private WireMockForwardingHandler? _handler;
    private HttpClient? _httpClient;
    private ArtifactoryStorage? _storage;
    private string _expectedSha256 = string.Empty;
    private StorageWriteReceipt? _receipt;
    private List<long> _progress = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("an Artifactory WireMock server configured for upload metadata range download and delete")]
    public void GivenArtifactoryRoundTripServer()
    {
        _server = WireMockServer.Start();
        _expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(SamplePdf));
        const string artifactPath = "/artifactory/generic-local/uploads/releases/2026/report.pdf";

        _server.Given(
                Request.Create()
                    .WithPath(artifactPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "company.jfrog.io")
                    .WithHeader("Authorization", "Bearer jfrog-integ-token")
                    .UsingHead())
            .InScenario("artifactory-lifecycle")
            .WillSetStateTo("checked")
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NotFound));

        _server.Given(
                Request.Create()
                    .WithPath(new WireMock.Matchers.WildcardMatcher($"{artifactPath};*"))
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "company.jfrog.io")
                    .WithHeader("Authorization", "Bearer jfrog-integ-token")
                    .WithHeader("X-Checksum-Sha256", _expectedSha256)
                    .UsingPut())
            .InScenario("artifactory-lifecycle")
            .WhenStateIs("checked")
            .WillSetStateTo("stored")
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.Created)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody($$$"""{"repo":"generic-local","checksums":{"sha256":"{{{_expectedSha256}}}"}}"""));

        _server.Given(
                Request.Create()
                    .WithPath(artifactPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "company.jfrog.io")
                    .WithHeader("Authorization", "Bearer jfrog-integ-token")
                    .UsingHead())
            .InScenario("artifactory-lifecycle")
            .WhenStateIs("stored")
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.OK)
                    .WithHeader("X-Checksum-Sha256", _expectedSha256)
                    .WithHeader(
                        "Content-Length",
                        SamplePdf.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .WithHeader("Content-Type", "application/pdf"));

        _server.Given(
                Request.Create()
                    .WithPath(artifactPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "company.jfrog.io")
                    .WithHeader("Authorization", "Bearer jfrog-integ-token")
                    .WithHeader("Range", "bytes=0-15")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.PartialContent)
                    .WithHeader("X-Checksum-Sha256", _expectedSha256)
                    .WithHeader("Content-Type", "application/pdf")
                    .WithHeader("Content-Range", $"bytes 0-15/{SamplePdf.Length}")
                    .WithBody(SamplePdf[..16]));

        _server.Given(
                Request.Create()
                    .WithPath(artifactPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "company.jfrog.io")
                    .WithHeader("Authorization", "Bearer jfrog-integ-token")
                    .UsingGet())
            .AtPriority(10)
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.OK)
                    .WithHeader("X-Checksum-Sha256", _expectedSha256)
                    .WithHeader("Content-Type", "application/pdf")
                    .WithBody(SamplePdf));

        _server.Given(
                Request.Create()
                    .WithPath(artifactPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "company.jfrog.io")
                    .WithHeader("Authorization", "Bearer jfrog-integ-token")
                    .UsingDelete())
            .InScenario("artifactory-delete")
            .WillSetStateTo("deleted")
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NoContent));

        _server.Given(
                Request.Create()
                    .WithPath(artifactPath)
                    .WithHeader(WireMockForwardingHandler.OriginalHostHeader, "company.jfrog.io")
                    .UsingDelete())
            .InScenario("artifactory-delete")
            .WhenStateIs("deleted")
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NotFound));

        InitializeStorage(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["env"] = "integ",
            });
    }

    [Given("an Artifactory WireMock server configured for conflict and error mapping")]
    public void GivenArtifactoryErrorServer()
    {
        _server = WireMockServer.Start();

        _server.Given(
                Request.Create()
                    .WithPath("/artifactory/generic-local/uploads/existing.bin")
                    .UsingHead())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK));

        _server.Given(
                Request.Create()
                    .WithPath("/artifactory/generic-local/uploads/missing.bin")
                    .UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NotFound));

        _server.Given(
                Request.Create()
                    .WithPath("/artifactory/generic-local/uploads/oob.bin")
                    .WithHeader("Range", "bytes=999-")
                    .UsingGet())
            .RespondWith(
                Response.Create()
                    .WithStatusCode((int)HttpStatusCode.RequestedRangeNotSatisfiable)
                    .WithHeader("Content-Range", "bytes */50"));

        InitializeStorage(properties: null);
    }

    [When("I write a payload to Artifactory key {string}")]
    public async Task WhenWritePayloadAsync(string key)
    {
        _progress = [];
        await using var source = new MemoryStream(SamplePdf, writable: false);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(key, "application/pdf", SamplePdf.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [Then("the Artifactory receipt version matches the SHA-256 digest and progress reached completion")]
    public void ThenReceiptAndProgressMatch()
    {
        _receipt.Should().NotBeNull();
        _receipt.Version.Should().Be(_expectedSha256);
        _progress.Should().NotBeEmpty();
        _progress[^1].Should().Be(SamplePdf.Length);
    }

    [Then("Artifactory metadata full read and byte-range read match the uploaded payload")]
    public async Task ThenMetadataAndReadsMatchAsync()
    {
        var metadata = await _storage!.GetMetadataAsync(_receipt!.Id, Token);
        metadata.Length.Should().Be(SamplePdf.Length);
        metadata.Sha256.Should().Be(_expectedSha256);
        metadata.Version.Should().Be(_expectedSha256);

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(_receipt.Id), Token))
        {
            full.Version.Should().Be(_expectedSha256);
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(SamplePdf);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(_receipt.Id, new StorageByteRange(0, 15)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.ContentRange.Should().Be(new StorageContentRange(0, 15, SamplePdf.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(SamplePdf[..16]);
        }
    }

    [Then("deleting the Artifactory receipt twice is idempotent")]
    public async Task ThenDeletingTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        var deletes = _server!.LogEntries
            .Where(e => string.Equals(e.RequestMessage!.Method, "DELETE", StringComparison.OrdinalIgnoreCase))
            .ToList();
        deletes.Should().HaveCount(2);
    }

    [Then("Artifactory rejects duplicate write with AlreadyExists and maps NotFound and RangeNotSatisfiable")]
    public async Task ThenErrorsAreMappedAsync()
    {
        await using var src = new MemoryStream(SamplePdf, writable: false);
        var dup = async () => await _storage!.WriteAsync(
            new StorageWriteRequest("existing.bin", "application/octet-stream", SamplePdf.Length, Overwrite: false),
            src,
            Token);
        (await dup.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);

        var notFound = async () => await _storage!.OpenReadAsync(new StorageReadRequest("missing.bin"), Token);
        (await notFound.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        var oob = async () => await _storage!.OpenReadAsync(
            new StorageReadRequest("oob.bin", new StorageByteRange(999)),
            Token);
        var oobEx = (await oob.Should().ThrowAsync<StorageException>()).Which;
        oobEx.Error.Should().Be(StorageError.RangeNotSatisfiable);
        oobEx.TotalLength.Should().Be(50);
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
        _handler?.Dispose();
        _server?.Dispose();
    }

    private void InitializeStorage(IReadOnlyDictionary<string, string>? properties)
    {
        _httpClient?.Dispose();
        _handler?.Dispose();
        _handler = new WireMockForwardingHandler(new Uri(_server!.Url!));
#pragma warning disable IDISP014 // Per-scenario test HttpClient wraps ephemeral WireMock handler.
        _httpClient = new HttpClient(_handler);
#pragma warning restore IDISP014
        _storage = new ArtifactoryStorage(
            _httpClient,
            new ArtifactoryStorageOptions
            {
                BaseUri = new Uri("https://company.jfrog.io/artifactory"),
                Repository = "generic-local",
                Prefix = "uploads",
                PreventOverwrite = true,
                AuthenticateAsync = ArtifactoryAuthentication.AccessToken("jfrog-integ-token"),
                Properties = properties,
            });
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        public void Report(long value) => onReport?.Invoke(value);
    }
}

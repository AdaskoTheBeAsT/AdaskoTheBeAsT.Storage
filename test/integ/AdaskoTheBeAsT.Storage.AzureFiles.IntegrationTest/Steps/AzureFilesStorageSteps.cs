using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Azure.Storage;
using Azure.Storage.Files.Shares;
using Reqnroll;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.Server;
using Xunit;
using WireMockResponse = WireMock.ResponseBuilders.Response;

namespace AdaskoTheBeAsT.Storage.AzureFiles.IntegrationTest.Steps;

[Binding]
public sealed class AzureFilesStorageSteps : IDisposable
{
    private const int FourMiB = 4 * 1024 * 1024;
    private static readonly byte[] SamplePayload = "azure-files-streaming-download-bytes"u8.ToArray();

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly List<long> _progress = [];
    private AzureFilesStorage? _storage;
    private StorageWriteReceipt? _receipt;
    private byte[]? _multiChunkPayload;
    private StorageException? _caughtException;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("an Azure Files WireMock server is configured for write, read, metadata, and delete")]
    public void GivenWireMockConfiguredForFullLifecycle()
    {
        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*.partial"))
                    .WithParam("comp", "range")
                    .UsingPut())
            .AtPriority(1)
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(201)
                    .WithHeader("x-ms-request-id", "req-range")
                    .WithHeader("ETag", "\"0x1\""));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*.partial"))
                    .UsingPut())
            .AtPriority(2)
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(201)
                    .WithHeader("x-ms-request-id", "req-create")
                    .WithHeader("ETag", "\"0x1\""));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*"))
                    .WithParam("comp", "rename")
                    .UsingPut())
            .AtPriority(1)
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(200)
                    .WithHeader("x-ms-request-id", "req-rename")
                    .WithHeader("ETag", "\"0xAZF1\""));

        _server.Given(
                Request.Create()
                    .WithPath("/testaccount/uploads/validated/images/pixel.png")
                    .UsingHead())
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "image/png")
                    .WithHeader("Content-Length", SamplePayload.Length.ToString(CultureInfo.InvariantCulture))
                    .WithHeader("ETag", "\"0xAZF1\"")
                    .WithHeader("x-ms-request-id", "req-head"));

        _server.Given(
                Request.Create()
                    .WithPath("/testaccount/uploads/validated/images/pixel.png")
                    .WithHeader("x-ms-range", "bytes=0-10")
                    .UsingGet())
            .AtPriority(1)
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(206)
                    .WithHeader("Content-Type", "image/png")
                    .WithHeader("ETag", "\"0xAZF1\"")
                    .WithHeader(
                        "Content-Range",
                        string.Create(CultureInfo.InvariantCulture, $"bytes 0-10/{SamplePayload.Length}"))
                    .WithHeader("x-ms-request-id", "req-dl-range")
                    .WithBody(SamplePayload[..11]));

        _server.Given(
                Request.Create()
                    .WithPath("/testaccount/uploads/validated/images/pixel.png")
                    .UsingGet())
            .AtPriority(2)
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "image/png")
                    .WithHeader("ETag", "\"0xAZF1\"")
                    .WithHeader("x-ms-request-id", "req-dl-full")
                    .WithBody(SamplePayload));

        _server.Given(
                Request.Create()
                    .WithPath("/testaccount/uploads/validated/images/pixel.png")
                    .UsingDelete())
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(202)
                    .WithHeader("x-ms-request-id", "req-delete"));

        _storage = new AzureFilesStorage(CreateDirectoryClient(_server.Url!));
    }

    [Given("an Azure Files WireMock server is configured for multi-chunk upload")]
    public void GivenWireMockConfiguredForMultiChunk()
    {
        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*.partial"))
                    .WithParam("comp", "range")
                    .UsingPut())
            .AtPriority(1)
            .RespondWith(WireMockResponse.Create().WithStatusCode(201).WithHeader("x-ms-request-id", "req-range"));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*.partial"))
                    .UsingPut())
            .AtPriority(2)
            .RespondWith(WireMockResponse.Create().WithStatusCode(201).WithHeader("x-ms-request-id", "req-create"));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*"))
                    .WithParam("comp", "rename")
                    .UsingPut())
            .AtPriority(1)
            .RespondWith(WireMockResponse.Create().WithStatusCode(200).WithHeader("x-ms-request-id", "req-rename"));

        _storage = new AzureFilesStorage(CreateDirectoryClient(_server.Url!));
    }

    [Given("an Azure Files WireMock server that returns 409 Conflict on rename")]
    public void GivenWireMockConflictOnRename()
    {
        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*.partial"))
                    .WithParam("comp", "range")
                    .UsingPut())
            .AtPriority(1)
            .RespondWith(WireMockResponse.Create().WithStatusCode(201).WithHeader("x-ms-request-id", "req-range"));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*.partial"))
                    .UsingPut())
            .AtPriority(2)
            .RespondWith(WireMockResponse.Create().WithStatusCode(201).WithHeader("x-ms-request-id", "req-create"));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*"))
                    .WithParam("comp", "rename")
                    .UsingPut())
            .AtPriority(1)
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode((int)HttpStatusCode.Conflict)
                    .WithHeader("x-ms-error-code", "ResourceAlreadyExists")
                    .WithHeader("x-ms-request-id", "req-conflict"));

        _server.Given(
                Request.Create()
                    .WithPath(new WildcardMatcher("/testaccount/uploads/validated/*.partial"))
                    .UsingDelete())
            .RespondWith(WireMockResponse.Create().WithStatusCode(202).WithHeader("x-ms-request-id", "req-cleanup"));

        _storage = new AzureFilesStorage(CreateDirectoryClient(_server.Url!));
    }

    [Given("an Azure Files WireMock server that returns 404 NotFound for {string}")]
    public void GivenWireMockNotFound(string objectKey)
    {
        _server.Given(
                Request.Create()
                    .WithPath($"/testaccount/uploads/validated/{objectKey}")
                    .UsingGet())
            .RespondWith(
                WireMockResponse.Create()
                    .WithStatusCode(404)
                    .WithHeader("x-ms-error-code", "ResourceNotFound")
                    .WithHeader("x-ms-request-id", "req-dl-404"));

        _storage = new AzureFilesStorage(CreateDirectoryClient(_server.Url!));
    }

    [When("I write object {string} with content type {string} to Azure Files")]
    public async Task WhenIWriteObjectAsync(
        string objectKey,
        string contentType)
    {
        await using var source = new MemoryStream(SamplePayload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(objectKey, contentType, SamplePayload.Length),
            source,
            Token);
    }

    [When("I write a 4 MiB plus 1024 byte payload to Azure Files with progress tracking")]
    public async Task WhenIWriteMultiChunkPayloadAsync()
    {
        _multiChunkPayload = new byte[FourMiB + 1024];
        Random.Shared.NextBytes(_multiChunkPayload);

        await using var source = new MemoryStream(_multiChunkPayload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest("big.bin", "application/octet-stream", _multiChunkPayload.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [When("I attempt to write object {string} without overwrite to Azure Files")]
    public async Task WhenIAttemptToWriteWithoutOverwriteAsync(string objectKey)
    {
        await using var source = new MemoryStream(SamplePayload);
        try
        {
            await _storage!.WriteAsync(
                new StorageWriteRequest(objectKey, "application/octet-stream", SamplePayload.Length, Overwrite: false),
                source,
                Token);
        }
        catch (StorageException ex)
        {
            _caughtException = ex;
        }
    }

    [When("I attempt to open read for {string} from Azure Files")]
    public async Task WhenIAttemptToOpenReadAsync(string objectKey)
    {
        try
        {
            await using var result = await _storage!.OpenReadAsync(new StorageReadRequest(objectKey), Token);
        }
        catch (StorageException ex)
        {
            _caughtException = ex;
        }
    }

    [Then("Azure Files confirms the write receipt for {string}")]
    public void ThenConfirmsWriteReceipt(string objectKey)
    {
        _receipt.Should().NotBeNull();
        _receipt.Id.Should().Be(objectKey);
        _receipt.Version.Should().Be("\"0xAZF1\"");
    }

    [Then("Azure Files metadata for {string} matches the stored object")]
    public async Task ThenMetadataMatchesAsync(string objectKey)
    {
        var metadata = await _storage!.GetMetadataAsync(objectKey, Token);
        metadata.ObjectKey.Should().Be(objectKey);
        metadata.ContentType.Should().Be("image/png");
        metadata.Length.Should().Be(SamplePayload.Length);
        metadata.Version.Should().Be("\"0xAZF1\"");
    }

    [Then("Azure Files streams both full content and byte range 0 to 10 for {string}")]
    public async Task ThenStreamsFullAndRangeAsync(string objectKey)
    {
        await using (var full = await _storage!.OpenReadAsync(new StorageReadRequest(objectKey), Token))
        {
            full.ContentType.Should().Be("image/png");
            full.Version.Should().Be("\"0xAZF1\"");
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(SamplePayload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(objectKey, new StorageByteRange(0, 10)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.Length.Should().Be(11);
            partial.ContentRange.Should().Be(new StorageContentRange(0, 10, SamplePayload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(SamplePayload[..11]);
        }
    }

    [Then("deleting the Azure Files object sends a DELETE request")]
    public async Task ThenDeletingSendsDeleteRequestAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        _server.LogEntries.Should()
            .Contain(e =>
                string.Equals(e.RequestMessage!.Method, "DELETE", StringComparison.Ordinal)
                && e.RequestMessage.Path.EndsWith("/validated/images/pixel.png", StringComparison.Ordinal));
    }

    [Then("Azure Files uploads 2 ranges matching the original payload and reports cumulative progress")]
    public void ThenMultiChunkUploadsMatch()
    {
        _receipt.Should().NotBeNull();
        _progress.Should().Equal(FourMiB, _multiChunkPayload!.Length);

        var rangeEntries = _server.LogEntries
            .Where(e => e.RequestMessage!.RawQuery.Contains("comp=range", StringComparison.Ordinal))
            .ToList();
        rangeEntries.Should().HaveCount(2);
        var reassembled = rangeEntries[0].RequestMessage!.BodyAsBytes!
            .Concat(rangeEntries[1].RequestMessage!.BodyAsBytes!)
            .ToArray();
        reassembled.Should().Equal(_multiChunkPayload);
    }

    [Then("Azure Files throws StorageException with error AlreadyExists and deletes the partial file")]
    public void ThenThrowsAlreadyExistsAndCleansUp()
    {
        _caughtException.Should().NotBeNull();
        _caughtException.Error.Should().Be(StorageError.AlreadyExists);
        _server.LogEntries.Should()
            .Contain(e =>
                string.Equals(e.RequestMessage!.Method, "DELETE", StringComparison.Ordinal)
                && e.RequestMessage.Path.EndsWith(".partial", StringComparison.Ordinal));
    }

    [Then("Azure Files throws StorageException with error NotFound")]
    public void ThenThrowsNotFound()
    {
        _caughtException.Should().NotBeNull();
        _caughtException.Error.Should().Be(StorageError.NotFound);
    }

    public void Dispose() => _server.Dispose();

    private static ShareDirectoryClient CreateDirectoryClient(string baseUrl)
    {
        var credential = new StorageSharedKeyCredential("testaccount", Convert.ToBase64String(new byte[32]));
        var options = new ShareClientOptions();
        options.Retry.MaxRetries = 0;
        return new ShareDirectoryClient(
            new Uri($"{baseUrl.TrimEnd('/')}/testaccount/uploads/validated"),
            credential,
            options);
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        public void Report(long value) => onReport?.Invoke(value);
    }
}

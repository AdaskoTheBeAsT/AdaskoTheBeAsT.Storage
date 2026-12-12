using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Reqnroll;
using Xunit;

namespace AdaskoTheBeAsT.Storage.FileSystem.IntegrationTest;

[Binding]
public sealed class FileSystemStorageSteps : IDisposable
{
    private string? _rootDirectory;
    private FileSystemStorage? _store;
    private StorageWriteReceipt? _lastReceipt;

    [Given("a temporary filesystem storage store")]
    public void GivenATemporaryFilesystemStorageStore()
    {
        _rootDirectory = Path.Combine(Path.GetTempPath(), "ast-fs-integ-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_rootDirectory);
        _store = new FileSystemStorage(
            new FileSystemStorageOptions
            {
                StoreName = "integ-fs",
                RootDirectory = _rootDirectory,
                AllowDirectLocalPath = true,
                ComputeSha256Metadata = true,
            });
    }

    [When("I write {string} with content {string} and overwrite false")]
    public async Task WhenIWriteWithContentAndOverwriteFalseAsync(
        string objectKey,
        string content)
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = Encoding.UTF8.GetBytes(content);
        await using var stream = new MemoryStream(bytes);
        _lastReceipt = await _store!.WriteAsync(
            new StorageWriteRequest(objectKey, "text/plain", bytes.Length, Overwrite: false),
            stream,
            ct);
    }

    [Then("reading {string} bytes {long} to {long} should return {string}")]
    public async Task ThenReadingBytesShouldReturnAsync(
        string objectKey,
        long from,
        long to,
        string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var result = await _store!.OpenReadAsync(
            new StorageReadRequest(objectKey, new StorageByteRange(from, to), _lastReceipt?.Version),
            ct);
        result.IsPartial.Should().BeTrue();
        using var reader = new StreamReader(result.Content, Encoding.UTF8);
        (await reader.ReadToEndAsync(ct)).Should().Be(expected);
    }

    [Then("copying {string} to {string} should succeed")]
    public async Task ThenCopyingShouldSucceedAsync(
        string sourceKey,
        string destinationKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var copyReceipt = await _store!.CopyAsync(
            sourceKey,
            destinationKey,
            overwrite: false,
            _lastReceipt?.Version,
            ct);
        copyReceipt.Id.Should().Be(destinationKey);
        var meta = await _store.GetMetadataAsync(destinationKey, ct);
        meta.Length.Should().BePositive();
    }

    [Then("deleting {string} should remove it from storage")]
    public async Task ThenDeletingShouldRemoveItFromStorageAsync(string objectKey)
    {
        var ct = TestContext.Current.CancellationToken;
        await _store!.DeleteAsync(_lastReceipt ?? new StorageWriteReceipt(objectKey), ct);
        var act = () => _store.GetMetadataAsync(objectKey, ct);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    [Then("writing {string} again with overwrite false should fail with AlreadyExists")]
    public async Task ThenWritingAgainShouldFailWithAlreadyExistsAsync(string objectKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var act = async () =>
        {
            var bytes = Encoding.UTF8.GetBytes("v2");
            await using var stream = new MemoryStream(bytes);
            await _store!.WriteAsync(
                new StorageWriteRequest(objectKey, "text/plain", bytes.Length, Overwrite: false),
                stream,
                ct);
        };
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);
    }

    [Then("requesting metadata for {string} should fail with InvalidObjectKey")]
    public async Task ThenRequestingMetadataShouldFailWithInvalidObjectKeyAsync(string objectKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var act = () => _store!.GetMetadataAsync(objectKey, ct);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidObjectKey);
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Temp directory created per scenario.")]
    public void Dispose()
    {
        if (!string.IsNullOrEmpty(_rootDirectory)
            && Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }
}

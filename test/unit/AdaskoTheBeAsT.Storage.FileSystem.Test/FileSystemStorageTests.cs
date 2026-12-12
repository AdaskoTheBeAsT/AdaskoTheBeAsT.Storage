using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.FileSystem.Test;

public sealed class FileSystemStorageTests : IDisposable
{
    private readonly string _root;

    public FileSystemStorageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ast-fs-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Temp test directory created in constructor.")]
    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task WriteReadMetadataCopyAndDeleteShouldWorkEndToEndAsync()
    {
        var store = new FileSystemStorage(
            new FileSystemStorageOptions
            {
                StoreName = "local",
                RootDirectory = _root,
                AllowDirectLocalPath = true,
                ComputeSha256Metadata = true,
            });

        store.ProviderName.Should().Be(nameof(FileSystem));
        store.StoreName.Should().Be("local");
        store.SupportsDirectLocalPath.Should().BeTrue();

        var payload = Encoding.UTF8.GetBytes("hello storage world!");
        var reported = new List<long>();
        var progress = new Progress<long>(reported.Add);

        StorageWriteReceipt receipt;
        await using (var src = new MemoryStream(payload))
        {
            receipt = await store.WriteAsync(
                new StorageWriteRequest("uploads/nested/hello.txt", "text/plain", payload.Length),
                src,
                progress,
                TestContext.Current.CancellationToken);
        }

        receipt.Id.Should().Be("uploads/nested/hello.txt");
        receipt.Version.Should().NotBeNullOrWhiteSpace();

        var metadata = await store.GetMetadataAsync("uploads/nested/hello.txt", TestContext.Current.CancellationToken);
        metadata.Length.Should().Be(payload.Length);
        metadata.Version.Should().Be(receipt.Version);
        metadata.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(payload)));

        store.TryResolveTrustedLocalPath("uploads/nested/hello.txt", out var fullPath).Should().BeTrue();
        File.Exists(fullPath).Should().BeTrue();

        await using (var readResult = await store.OpenReadAsync(
                         new StorageReadRequest(
                             "uploads/nested/hello.txt",
                             new StorageByteRange(6, 12),
                             receipt.Version),
                         TestContext.Current.CancellationToken))
        {
            readResult.IsPartial.Should().BeTrue();
            readResult.ContentRange.Should().Be(new StorageContentRange(6, 12, payload.Length));
            using var reader = new StreamReader(readResult.Content, Encoding.UTF8);
            var slice = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
            slice.Should().Be("storage");
        }

        var copyReceipt = await store.CopyAsync(
            "uploads/nested/hello.txt",
            "archive/copy.txt",
            overwrite: false,
            expectedSourceVersion: receipt.Version,
            TestContext.Current.CancellationToken);
        copyReceipt.Id.Should().Be("archive/copy.txt");
        copyReceipt.Version.Should().NotBeNullOrWhiteSpace();

        await store.DeleteAsync(receipt, TestContext.Current.CancellationToken);
        var notFoundAct = () => store.GetMetadataAsync(
            "uploads/nested/hello.txt",
            TestContext.Current.CancellationToken);
        (await notFoundAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        // Idempotent delete on missing object
        await store.DeleteAsync(receipt, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WriteShouldRejectExistingWhenOverwriteFalseAndReplaceWhenTrueAsync()
    {
        var store = new FileSystemStorage("local", _root);
        var data1 = Encoding.UTF8.GetBytes("first");
        var data2 = Encoding.UTF8.GetBytes("second-version");

        await using (var ms1 = new MemoryStream(data1))
        {
            await store.WriteAsync(
                new StorageWriteRequest("doc.txt", "text/plain", data1.Length, Overwrite: false),
                ms1,
                TestContext.Current.CancellationToken);
        }

        var dupAct = async () =>
        {
            await using var ms2 = new MemoryStream(data2);
            await store.WriteAsync(
                new StorageWriteRequest("doc.txt", "text/plain", data2.Length, Overwrite: false),
                ms2,
                TestContext.Current.CancellationToken);
        };
        (await dupAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);

        await using (var ms3 = new MemoryStream(data2))
        {
            await store.WriteAsync(
                new StorageWriteRequest("doc.txt", "text/plain", data2.Length, Overwrite: true),
                ms3,
                TestContext.Current.CancellationToken);
        }

        var meta = await store.GetMetadataAsync("doc.txt", TestContext.Current.CancellationToken);
        meta.Length.Should().Be(data2.Length);
    }

    [Fact]
    public async Task OpenReadShouldRejectMismatchedIfMatchAndInvalidRangeAsync()
    {
        var store = new FileSystemStorage("local", _root);
        var data = Encoding.UTF8.GetBytes("0123456789");
        await using (var ms = new MemoryStream(data))
        {
            await store.WriteAsync(
                new StorageWriteRequest("nums.txt", "text/plain", data.Length),
                ms,
                TestContext.Current.CancellationToken);
        }

        var mismatchAct = async () =>
        {
            await using var _ = await store.OpenReadAsync(
                new StorageReadRequest("nums.txt", IfMatch: "\"wrong-etag\""),
                TestContext.Current.CancellationToken);
        };
        (await mismatchAct.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);

        var rangeAct = async () =>
        {
            await using var _ = await store.OpenReadAsync(
                new StorageReadRequest("nums.txt", Range: new StorageByteRange(50, 60)),
                TestContext.Current.CancellationToken);
        };
        (await rangeAct.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.RangeNotSatisfiable);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    [InlineData("/absolute/path.txt")]
    [InlineData("bad\\slash.txt")]
    [InlineData("ads:stream.txt")]
    public async Task InvalidObjectKeysShouldBeRejectedAsync(string invalidKey)
    {
        var store = new FileSystemStorage("local", _root, allowDirectLocalPath: true);

        var act = () => store.GetMetadataAsync(invalidKey, TestContext.Current.CancellationToken);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidObjectKey);

        store.TryResolveTrustedLocalPath(invalidKey, out var path).Should().BeFalse();
        path.Should().BeEmpty();
    }

    [Fact]
    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Test writes to isolated temp directory.")]
    [SuppressMessage(
        "Security",
        "SEC0116:Unvalidated file paths are passed to a file write API",
        Justification = "Test writes to isolated temp directory.")]
    public void TryResolveTrustedLocalPathShouldReturnFalseWhenDisabled()
    {
        var store = new FileSystemStorage("local", _root, allowDirectLocalPath: false);
        File.WriteAllText(Path.Combine(_root, "file.txt"), "data");

        store.SupportsDirectLocalPath.Should().BeFalse();
        store.TryResolveTrustedLocalPath("file.txt", out var fullPath).Should().BeFalse();
        fullPath.Should().BeEmpty();
    }

    [Fact]
    public void ServiceCollectionExtensionsShouldBindFromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Storage:FileSystem:Stores:0:StoreName"] = "primary",
                    ["Storage:FileSystem:Stores:0:RootDirectory"] = _root,
                    ["Storage:FileSystem:Stores:0:AllowDirectLocalPath"] = "true",
                })
            .Build();

        var services = new ServiceCollection();
        services.AddStorageFileSystem(config);
        using var provider = services.BuildServiceProvider();

        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        var readStore = resolver.ResolveRead("primary");
        readStore.ProviderName.Should().Be(nameof(FileSystem));
        var localStore = resolver.TryResolveCapability<ILocalFileStorage>("primary");
        localStore.Should().NotBeNull();
        localStore.SupportsDirectLocalPath.Should().BeTrue();
    }
}

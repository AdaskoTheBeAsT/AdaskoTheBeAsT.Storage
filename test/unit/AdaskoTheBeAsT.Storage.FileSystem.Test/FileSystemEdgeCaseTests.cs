using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.FileSystem.Test;

public sealed class FileSystemEdgeCaseTests : IDisposable
{
    private readonly string _root;

    public FileSystemEdgeCaseTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ast-fs-edge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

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
    public async Task FullReadWildcardIfMatchDeleteVersionMismatchAndCopyGuardsWorkAsync()
    {
        var store = new FileSystemStorage("local", _root, computeSha256Metadata: false);
        var payload = "hello full filesystem read"u8.ToArray();

        StorageWriteReceipt receipt;
        await using (var src = new MemoryStream(payload))
        {
            receipt = await store.WriteAsync(
                new StorageWriteRequest("sub/file.txt", "text/plain", payload.Length),
                src,
                Token);
        }

        // Full (non-range) read with wildcard IfMatch="*"
        await using (var full = await store.OpenReadAsync(new StorageReadRequest("sub/file.txt", IfMatch: "*"), Token))
        {
            full.IsPartial.Should().BeFalse();
            full.Length.Should().Be(payload.Length);
            using var reader = new StreamReader(full.Content, Encoding.UTF8);
            (await reader.ReadToEndAsync(Token)).Should().Be("hello full filesystem read");
        }

        // Metadata without SHA256
        var meta = await store.GetMetadataAsync("sub/file.txt", Token);
        meta.Sha256.Should().BeNull();

        // Copy with wrong expectedSourceVersion -> PreconditionFailed
        var badCopy = async () => await store.CopyAsync(
            "sub/file.txt",
            "sub/copy.txt",
            overwrite: false,
            expectedSourceVersion: "\"mismatch\"",
            Token);
        (await badCopy.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);

        // Delete with wrong receipt version -> PreconditionFailed
        var badDelete = async () =>
            await store.DeleteAsync(new StorageWriteReceipt("sub/file.txt", "\"wrong\""), Token);
        (await badDelete.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);

        // Delete on missing intermediate directory is a no-op
        await store.DeleteAsync(new StorageWriteReceipt("no/such/dir/file.txt"), Token);

        // Delete with matching version succeeds
        await store.DeleteAsync(receipt, Token);
    }

    [Fact]
    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Test operates strictly inside isolated temp directory.")]
    public async Task MissingDirectoriesCreateDirectoriesFlagDirectoryLeafAndLengthMismatchWorkAsync()
    {
        var missingRoot = Path.Combine(_root, "not-yet-created");

        // CreateDirectoriesOnWrite = false -> missing root throws NotFound on write, read, and delete is no-op
        var noCreateStore = new FileSystemStorage(
            "no-create",
            missingRoot,
            createDirectoriesOnWrite: false);

        await noCreateStore.DeleteAsync(new StorageWriteReceipt("a/b.txt"), Token);

        var readMissingRoot = async () => await noCreateStore.GetMetadataAsync("a.txt", Token);
        (await readMissingRoot.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        await using (var src = new MemoryStream("abc"u8.ToArray()))
        {
            var writeMissingRoot = async () => await noCreateStore.WriteAsync(
                new StorageWriteRequest("a.txt", "text/plain", 3),
                src,
                Token);
            (await writeMissingRoot.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.NotFound);
        }

        // Create root only, missing intermediate dir with CreateDirectoriesOnWrite = false -> NotFound
        Directory.CreateDirectory(missingRoot);
        await using (var src = new MemoryStream("abc"u8.ToArray()))
        {
            var writeMissingSub = async () => await noCreateStore.WriteAsync(
                new StorageWriteRequest("nested/a.txt", "text/plain", 3),
                src,
                Token);
            (await writeMissingSub.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.NotFound);
        }

        var readMissingSub = async () => await noCreateStore.GetMetadataAsync("nested/a.txt", Token);
        (await readMissingSub.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);

        // CreateDirectoriesOnWrite = true creates missing root automatically
        var autoRoot = Path.Combine(_root, "auto-created");
        var autoStore = new FileSystemStorage("auto", autoRoot, createDirectoriesOnWrite: true);
        await using (var src = new MemoryStream("ok"u8.ToArray()))
        {
            await autoStore.WriteAsync(new StorageWriteRequest("ok.txt", "text/plain", 2), src, Token);
        }

        Directory.Exists(autoRoot).Should().BeTrue();

        // Length mismatch triggers partial cleanup (TryDeleteFile) and InvalidRequest
        await using (var shortSrc = new MemoryStream("12"u8.ToArray()))
        {
            var mismatch = async () => await autoStore.WriteAsync(
                new StorageWriteRequest("mismatch.txt", "text/plain", 10),
                shortSrc,
                Token);
            (await mismatch.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.InvalidRequest);
        }

        Directory.GetFiles(autoRoot, "*.partial").Should().BeEmpty();

        // Object key pointing to an existing directory -> InvalidObjectKey on write and read
        Directory.CreateDirectory(Path.Combine(autoRoot, "adir"));
        var readDir = async () => await autoStore.GetMetadataAsync("adir", Token);
        (await readDir.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.InvalidObjectKey);

        await using (var src = new MemoryStream("x"u8.ToArray()))
        {
            var writeDir = async () => await autoStore.WriteAsync(
                new StorageWriteRequest("adir", "text/plain", 1),
                src,
                Token);
            (await writeDir.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.InvalidObjectKey);
        }

        // Invalid filename character (e.g. control char \x01 or Windows invalid char) -> InvalidObjectKey
        var invalidChar = Path.GetInvalidFileNameChars()[0];
        var badKey = $"bad{invalidChar}name.txt";
        var badKeyAct = async () => await autoStore.GetMetadataAsync(badKey, Token);
        (await badKeyAct.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);
    }

    [Fact]
    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Test operates strictly inside isolated temp directory.")]
    public async Task SymlinksAndReparsePointsAreRejectedWhenSupportedByOsAsync()
    {
        var outsideDir = Path.Combine(_root, "outside");
        var jailDir = Path.Combine(_root, "jail");
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(jailDir);
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "secret", Token);

        var store = new FileSystemStorage("jailed", jailDir);

        // Try creating a file symlink and directory symlink; skip gracefully if OS denies privilege
        var linkedDir = Path.Combine(jailDir, "linkdir");
        var linkedFile = Path.Combine(jailDir, "linkfile.txt");
        var linkedRoot = Path.Combine(_root, "linkroot");
        var canCreateSymlinks = false;
        try
        {
            Directory.CreateSymbolicLink(linkedDir, outsideDir);
            File.CreateSymbolicLink(linkedFile, outsideFile);
            Directory.CreateSymbolicLink(linkedRoot, jailDir);
            canCreateSymlinks = true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _ = ex;
        }

        if (!canCreateSymlinks)
        {
            return;
        }

        var readLinkFile = async () => await store.GetMetadataAsync("linkfile.txt", Token);
        (await readLinkFile.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        await using (var src = new MemoryStream("x"u8.ToArray()))
        {
            var writeLinkFile = async () => await store.WriteAsync(
                new StorageWriteRequest("linkfile.txt", "text/plain", 1),
                src,
                Token);
            (await writeLinkFile.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.InvalidObjectKey);
        }

        var readLinkDir = async () => await store.GetMetadataAsync("linkdir/secret.txt", Token);
        (await readLinkDir.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        var readLinkDirAsLeaf = async () => await store.GetMetadataAsync("linkdir", Token);
        (await readLinkDirAsLeaf.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        var delLinkDir = async () => await store.DeleteAsync(new StorageWriteReceipt("linkdir/secret.txt"), Token);
        (await delLinkDir.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        var rootLinkStore = new FileSystemStorage("rootlink", linkedRoot);
        var readRootLink = async () => await rootLinkStore.GetMetadataAsync("any.txt", Token);
        (await readRootLink.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        var delRootLink = async () => await rootLinkStore.DeleteAsync(new StorageWriteReceipt("any.txt"), Token);
        (await delRootLink.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);
    }

    [Fact]
    public void ServiceCollectionActionOverloadAndEmptyConfigurationWork()
    {
        var services = new ServiceCollection();
        services.AddStorageFileSystem(opts =>
        {
            opts.StoreName = "action-store";
            opts.RootDirectory = _root;
            opts.AllowDirectLocalPath = true;
        });

        var emptyConfig = new ConfigurationBuilder().Build();
        services.AddStorageFileSystem(emptyConfig);

        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        resolver.ResolveRead("action-store").Should().BeOfType<FileSystemStorage>();
    }
}

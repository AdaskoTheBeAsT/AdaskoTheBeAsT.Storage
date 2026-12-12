using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Renci.SshNet;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Sftp.Test;

public sealed class SftpStorageTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RejectsInvalidKeysUnpinnedHostKeyAndIfMatchBeforeConnectingAsync()
    {
        var connection = new PasswordConnectionInfo("127.0.0.1", "test", "not-used");
        var validFingerprint = Convert.ToBase64String(new byte[32]).TrimEnd('=');

        Action wrongFingerprint = () => _ = new SftpStorage(
            new SftpStorageOptions
            {
                Connection = connection,
                Directory = "/incoming",
                HostKeySha256 = "AAAA",
            });
        wrongFingerprint.Should().ThrowExactly<ArgumentException>();

        Action traversalDir = () => _ = new SftpStorage(
            new SftpStorageOptions
            {
                Connection = connection,
                Directory = "/incoming/../other",
                HostKeySha256 = validFingerprint,
            });
        traversalDir.Should().ThrowExactly<ArgumentException>();

        var storage = new SftpStorage(
            new SftpStorageOptions
            {
                Connection = connection,
                Directory = "/incoming",
                HostKeySha256 = "SHA256:" + validFingerprint,
            });

        storage.StoreName.Should().Be("sftp");
        storage.ProviderName.Should().Be(nameof(Sftp));

        var deleteUnsafe = async () => await storage.DeleteAsync(new StorageWriteReceipt("../unsafe"), Token);
        (await deleteUnsafe.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        var openUnsafe = async () => await storage.OpenReadAsync(new StorageReadRequest("../unsafe"), Token);
        (await openUnsafe.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        var metaUnsafe = async () => await storage.GetMetadataAsync("/leading-slash", Token);
        (await metaUnsafe.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);

        var ifMatch = async () => await storage.OpenReadAsync(
            new StorageReadRequest("safe/file.bin", IfMatch: "\"v1\""),
            Token);
        (await ifMatch.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.PreconditionFailed);

        await using var badStream = new MemoryStream([1, 2, 3]);
        var writeUnsafe = async () => await storage.WriteAsync(
            new StorageWriteRequest("a/../b", "application/octet-stream", 3),
            badStream,
            Token);
        (await writeUnsafe.Should().ThrowAsync<StorageException>()).Which.Error.Should()
            .Be(StorageError.InvalidObjectKey);
    }

    [Fact]
    public void AddStorageSftpRegistersUnifiedStoreInResolver()
    {
        var connection = new PasswordConnectionInfo("127.0.0.1", "test", "not-used");
        var validFingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=');

        var services = new ServiceCollection();
        services.AddStorageSftp(
            new SftpStorageOptions
            {
                StoreName = "sftp-drop",
                Connection = connection,
                Directory = "/incoming",
                HostKeySha256 = validFingerprint,
            });
        services.AddStorageSftp(_ => new SftpStorageOptions
        {
            StoreName = "sftp-archive",
            Connection = connection,
            Directory = "/archive",
            HostKeySha256 = validFingerprint,
        });

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();

        resolver.ResolveRead("sftp-drop").Should().BeOfType<SftpStorage>();
        resolver.ResolveWrite("sftp-drop").Should().BeOfType<SftpStorage>();
        resolver.ResolveRead("sftp-archive").Should().BeOfType<SftpStorage>();
        resolver.ResolveWrite("sftp-archive").Should().BeOfType<SftpStorage>();
    }
}

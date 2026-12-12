using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using FluentFTP;
using Reqnroll;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Ftp.IntegrationTest;

[Binding]
public sealed class FtpStorageSteps : IAsyncDisposable
{
    private const int PassivePortCount = 8;
    private const string Username = "uploader";
    private const string RemoteDirectory = "/home/uploader/upload";
    private readonly string _password = $"ftps-{Guid.NewGuid():N}";

    private IContainer? _container;
    private string _host = "127.0.0.1";
    private int _port;
    private string _certificateSha256 = string.Empty;
    private FtpStorage? _storage;
    private byte[] _payload = [];
    private string _objectKey = string.Empty;
    private StorageWriteReceipt? _receipt;
    private List<long> _progress = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Given("a running Explicit FTPS container with a pinned certificate")]
    public async Task GivenRunningFtpsContainerAsync()
    {
        var (certPem, keyPem, fingerprint) = GenerateSelfSignedCertificate();
        _certificateSha256 = fingerprint;

        var passiveBase = ReserveContiguousPortBlock(PassivePortCount);
        var passiveMax = passiveBase + PassivePortCount - 1;

        var builder = new ContainerBuilder("delfer/alpine-ftp-server:latest")
            .WithPortBinding(21, assignRandomHostPort: true)
            .WithEnvironment("USERS", $"{Username}|{_password}|/home/{Username}")
            .WithEnvironment("ADDRESS", "127.0.0.1")
            .WithEnvironment("MIN_PORT", passiveBase.ToString(CultureInfo.InvariantCulture))
            .WithEnvironment("MAX_PORT", passiveMax.ToString(CultureInfo.InvariantCulture))
            .WithEnvironment("TLS_CERT", "/etc/vsftpd/cert.pem")
            .WithEnvironment("TLS_KEY", "/etc/vsftpd/key.pem")
            .WithResourceMapping(
                Encoding.ASCII.GetBytes(certPem),
                FilePath.Of("/etc/vsftpd/cert.pem"),
                0,
                0,
                UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead)
            .WithResourceMapping(
                Encoding.ASCII.GetBytes(keyPem),
                FilePath.Of("/etc/vsftpd/key.pem"),
                0,
                0,
                UnixFileModes.UserRead)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(21));

        for (var p = passiveBase; p <= passiveMax; p++)
        {
            builder = builder.WithPortBinding(p, p);
        }

        _container = builder.Build();
        await _container.StartAsync(Token);

        var exec = await _container.ExecAsync(
            ["/bin/sh", "-c", $"mkdir -p /home/{Username}/upload && chown -R {Username} /home/{Username}/upload"],
            Token);
        if (exec.ExitCode != 0)
        {
            throw new InvalidOperationException($"Failed to initialize FTPS upload directory: {exec.Stderr}");
        }

        _host = _container.Hostname;
        _port = _container.GetMappedPublicPort(21);
        _storage = new FtpStorage(CreateOptions());
    }

    [When("I write a {int} byte payload to FTPS")]
    public async Task WhenWritePayloadAsync(int length)
    {
        _payload = new byte[length];
        Random.Shared.NextBytes(_payload);
        _objectKey = Guid.NewGuid().ToString("N");

        await using var source = new MemoryStream(_payload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", _payload.Length),
            source,
            Token);
    }

    [When("I write a multi-chunk {int} byte payload to FTPS with progress")]
    public async Task WhenWriteMultiChunkPayloadAsync(int length)
    {
        _payload = new byte[length];
        Random.Shared.NextBytes(_payload);
        _objectKey = Guid.NewGuid().ToString("N");
        _progress = [];

        await using var source = new MemoryStream(_payload);
        _receipt = await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", _payload.Length),
            source,
            new SyncProgress(_progress.Add),
            Token);
    }

    [Then("FTPS metadata full read and byte-range read match the payload")]
    public async Task ThenMetadataAndReadsMatchAsync()
    {
        var metadata = await _storage!.GetMetadataAsync(_receipt!.Id, Token);
        metadata.Length.Should().Be(_payload.Length);

        await using (var full = await _storage.OpenReadAsync(new StorageReadRequest(_receipt.Id), Token))
        {
            full.Length.Should().Be(_payload.Length);
            full.SupportsRange.Should().BeTrue();
            await using var ms = new MemoryStream();
            await full.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload);
        }

        await using (var partial = await _storage.OpenReadAsync(
                         new StorageReadRequest(_receipt.Id, new StorageByteRange(400, 1399)),
                         Token))
        {
            partial.IsPartial.Should().BeTrue();
            partial.Length.Should().Be(1000);
            partial.ContentRange.Should().Be(new StorageContentRange(400, 1399, _payload.Length));
            await using var ms = new MemoryStream();
            await partial.Content.CopyToAsync(ms, Token);
            ms.ToArray().Should().Equal(_payload[400..1400]);
        }
    }

    [Then("FTPS returns NotFound for missing keys and RangeNotSatisfiable for out-of-range reads")]
    public async Task ThenErrorsAreMappedAsync()
    {
        var oob = async () => await _storage!.OpenReadAsync(
            new StorageReadRequest(_receipt!.Id, new StorageByteRange(_payload.Length + 10)),
            Token);
        (await oob.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.RangeNotSatisfiable);

        var missing = async () => await _storage!.OpenReadAsync(
            new StorageReadRequest(Guid.NewGuid().ToString("N")),
            Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    [Then("deleting the FTPS object twice is idempotent")]
    public async Task ThenDeleteTwiceIsIdempotentAsync()
    {
        await _storage!.DeleteAsync(_receipt!, Token);
        await _storage.DeleteAsync(_receipt!, Token);

        var missing = async () => await _storage.GetMetadataAsync(_receipt!.Id, Token);
        (await missing.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
    }

    [Then("FTPS progress reported completion duplicate write is rejected and no partial files remain")]
    public async Task ThenProgressDuplicateAndCleanupVerifiedAsync()
    {
        _progress.Should().HaveCountGreaterThan(1);
        _progress[^1].Should().Be(_payload.Length);

        await using var duplicate = new MemoryStream(new byte[64]);
        var overwrite = async () => await _storage!.WriteAsync(
            new StorageWriteRequest(_objectKey, "application/octet-stream", 64),
            duplicate,
            Token);
        (await overwrite.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.AlreadyExists);

        await using var verify = CreateTrustedClient();
        await verify.Connect(Token);
        var items = await verify.GetListing(RemoteDirectory, Token);
        items.Select(i => i.Name).Should().NotContain(name => name.EndsWith(".partial", StringComparison.Ordinal));
        await _storage!.DeleteAsync(_receipt!, Token);
    }

    [Then("writing to FTPS with a mismatched certificate pin fails")]
    public async Task ThenMismatchedPinFailsAsync()
    {
        var wrongFingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=');
        var storage = new FtpStorage(CreateOptions(wrongFingerprint));
        await using var data = new MemoryStream("blocked"u8.ToArray());

        var act = async () => await storage.WriteAsync(
            new StorageWriteRequest(Guid.NewGuid().ToString("N"), "text/plain", data.Length),
            data,
            Token);
        await act.Should().ThrowAsync<StorageException>();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private static (string CertPem, string KeyPem, string Sha256Base64) GenerateSelfSignedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        var certPem = cert.ExportCertificatePem();
        var keyPem = rsa.ExportPkcs8PrivateKeyPem();
        var sha256 = "SHA256:" + Convert.ToBase64String(cert.GetCertHash(HashAlgorithmName.SHA256)).TrimEnd('=');
        return (certPem, keyPem, sha256);
    }

    private static int ReserveContiguousPortBlock(int count)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var start = Random.Shared.Next(32000, 58000 - count);
            var listeners = new List<TcpListener>(count);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var listener = new TcpListener(IPAddress.Loopback, start + i);
                    listener.Start();
                    listeners.Add(listener);
                }

                return start;
            }
#pragma warning disable CC0004 // Port in use; try another range.
            catch (SocketException)
            {
                // Port in use; try another range.
            }
#pragma warning restore CC0004
            finally
            {
                foreach (var listener in listeners)
                {
                    listener.Stop();
                }
            }
        }

        throw new InvalidOperationException("Unable to reserve a contiguous passive FTP port range.");
    }

    private FtpStorageOptions CreateOptions(string? certificateSha256 = null) =>
        new()
        {
            Host = _host,
            Port = _port,
            Username = Username,
            Password = _password,
            Directory = RemoteDirectory,
            EncryptionMode = FtpEncryptionMode.Explicit,
            CertificateSha256 = certificateSha256 ?? _certificateSha256,
            DataConnectionType = FtpDataConnectionType.PASV,
        };

    private AsyncFtpClient CreateTrustedClient()
    {
        var raw = _certificateSha256["SHA256:".Length..];
        var expected = Convert.FromBase64String(raw.PadRight(((raw.Length + 3) / 4) * 4, '='));
        var client = new AsyncFtpClient(
            _host,
            new NetworkCredential(Username, _password),
            _port,
            new FtpConfig
            {
                EncryptionMode = FtpEncryptionMode.Explicit,
                DataConnectionEncryption = true,
                DataConnectionType = FtpDataConnectionType.PASV,
            });
        client.ValidateCertificate += (
                _,
                e) =>
            e.Accept = e.Certificate is not null
                       && CryptographicOperations.FixedTimeEquals(
                           expected,
                           e.Certificate.GetCertHash(HashAlgorithmName.SHA256));
        return client;
    }

    private sealed class SyncProgress(Action<long> onReport) : IProgress<long>
    {
        private readonly Action<long> _onReport = onReport;

        public void Report(long value) => _onReport?.Invoke(value);
    }
}
